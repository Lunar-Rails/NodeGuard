# Auto channel open

Auto channel open proposes a new channel to a peer when two things are true: the route to that peer has been earning us fees, and we have recently been turning payments to it away for lack of outbound liquidity. The channel always has the same size, set per node. Peers we want channels with regardless can be [reserved](#reserved-peers) a share of the budget. A swap provider the node swaps out through [never gets one](#swap-providers).

[`AutoChannelOpenJob`](../src/Jobs/AutoChannelOpenJob.cs) runs every 30 minutes (every minute in a dev environment) as part of the routing engine (see [routing-engine.md](routing-engine.md)). It writes recommendations, which an operator promotes from the Routing Management page. In **Auto** mode the job promotes them itself. Either way a promotion only creates a channel open request: funding still goes through the usual approval and signing flow.

## The rule

The job looks at every peer we have an open channel with that refused at least one forward in the shortage window, and recommends a channel when all of the following hold:

| # | Check | Default |
|---|---|---|
| 1 | **The route works.** Fees earned on settled forwards out to the peer over the last `AUTO_CHANNEL_OPEN_LOOKBACK_DAYS` are at least `AUTO_CHANNEL_OPEN_MIN_EARNED_FEE_SATS`. | 7 days, 50,000 sats |
| 2 | **We were short recently.** Forwards to the peer refused with `INSUFFICIENT_BALANCE` over the last `AUTO_CHANNEL_OPEN_SHORTAGE_HOURS` number at least `AUTO_CHANNEL_OPEN_MIN_REFUSALS`. | 6 h, 5 refusals |
| 3 | **We are still short now.** Usable outbound to the peer (local balance minus the channel reserve) is below `AUTO_CHANNEL_OPEN_LOW_OUTBOUND_PCT` of the capacity we have with it. | 20% |
| 4 | **Not on cooldown.** No recommendation to the peer was promoted or dismissed in the last `AUTO_CHANNEL_OPEN_PEER_COOLDOWN_HOURS`. | 6 h |
| 5 | **The channel has a price.** LND reports an outbound fee policy for at least one channel to the peer. | |
| 6 | **The node can pay for it.** The node's channel size fits both the funding wallet and the remaining budget. | |

The size is never adjusted: a peer whose channel doesn't fit the wallet or the budget is skipped, not given a smaller channel. Qualifying peers are taken highest earned fee first, at most `AUTO_CHANNEL_OPEN_MAX_PLANS_PER_RUN` (5) per node per run. Every evaluated peer that doesn't qualify is logged with the reason.

**Peers, not channels.** All the evidence is summed over our open channels to the peer. LND forwards non-strictly: it may send an HTLC over any of our channels to the next hop, so a peer's fees and refusals are spread over its channels and only the total means anything. Evidence recorded on a channel that has since closed is dropped, since nothing maps it back to the peer.

**Where the numbers come from.**
- Earned fees, and the amount routed shown next to them, come from the forwards that [`NodeHtlcSubscribeJob`](../src/Jobs/NodeHtlcSubscribeJob.cs) records in `ForwardingHtlcEvents`.
- Refusals are the forwards that failed at our own link (`LinkFailEvent`) with `INSUFFICIENT_BALANCE`. That is the only failure a new channel fixes: `HTLC_EXCEEDS_MAX` is our own ceiling, and a failure further down the route says nothing about our balance.
- Outbound and capacity come from LND's `ListChannels` at the time of the run. Check 3 matters because the refusals are history: a rebalance or a payment the other way may have refilled the peer since.
- What the wallet can fund is computed from the wallet's spendable coins (locked and frozen ones excluded) at mempool's hour fee rate, leaving room for the funding fee and a change output.

## Swap providers

A node gets no recommendation to a swap provider it swaps out through. The swap-outs are our own payments to the provider, so they would drain the new channel as soon as it opened.

A node swaps out through every provider it gives a weight above 0 (Loop alone when none has one), however small the weight. The provider's Lightning nodes are listed by pubkey (see below). A peer on the list of such a provider is rejected before any other check, [reserved](#reserved-peers) or not, and logged with the reason. An open recommendation to it expires on the next run. A provider the node gives no weight is treated like any other peer.

The check is only on recommendations: a channel open request created by hand is not stopped.

Each provider's list has a default, the provider's mainnet nodes:

| Variable | Default |
|---|---|
| `LOOP_NODE_PUBKEYS` | `021c97a90a411ff2b10dc2a8e32de2f29d2fa49d41bfbb52bd416e460db0747d0d` |
| `FORTYSWAP_NODE_PUBKEYS` | empty: 40swap is not blocked until its nodes are listed |
| `SPARK_NODE_PUBKEYS` | `039174f846626c6053ba80f5443d0db33da384f1dde135bf7080ba1eec465019c3`, `02a98e8c590a1b5602049d6b21d8f4c8861970aa310762f42eae1b2be88372e924` |

Setting a variable replaces its default, it does not add to it: list every pubkey, comma-separated. An empty value clears the list, so that provider is no longer blocked.

## Modes and promotion

Each node runs in one of two modes:
- **Recommendation**: the job only writes recommendations. They show on the Routing Management page, where an operator creates the request or dismisses the recommendation.
- **Auto**: the job also promotes each recommendation itself, at the node's channel size. With the node in dry run, recommendations are still written but never promoted.

**Swap-out.** A new channel adds its capacity to the node's local balance. When that would leave the balance over the node's swap-out threshold by enough for automatic liquidity management to swap it back out ([`SwapOutForecast`](../src/Services/SwapOutForecast.cs)), the job in Auto mode doesn't promote: the recommendation stays open on the panel and the job logs a warning. An operator who promotes it there gets the same warning and confirms. The balance is LND's local balance plus pending opens, plus what the run has already promoted. If it can't be read, nothing is promoted in that run.

Promoting creates a `ChannelOperationRequest` to open a public channel to the peer from the node's funding wallet, at mempool's economy fee rate. From the panel the operator can change the capacity first. The request's description summarises the evidence, so an approver sees why it exists. Then:
- With a **hot wallet** that needs no human signature, the template PSBT is built and `ChannelOpenJob` is scheduled straight away. If the template can't be built (no spendable coins), the request fails.
- Otherwise the request stays **Pending** for the wallet's signers, like any other channel open.

**The fee the channel opens at.** A new channel arrives with all its balance on our side, so at the node's default fee it would become the cheapest route to a peer we already know is in demand. It opens instead at the highest fee rate we currently charge on our channels to that peer, with the base fee of that same channel. The policy is captured with the evidence on every run, and the channel opens at the one captured last, without asking LND again at promotion. The one exception is a reserved peer we have no fee to copy from, usually because we have no channel with it yet: its channel opens at the fee rate and base fee set on its reservation.

## Reserved peers

Some peers need channels whether or not they earn us anything: a peer we mostly pay ourselves rather than forward to never earns fees on the route, so it never passes check 1. Each node can list such peers on the Nodes page (Automatic Channel Opening ▸ Reserved Peers). Each one is a node registered in NodeGuard, picked from a list, with a share of the budget in percent, a fee rate and a base fee. The shares of a node add up to at most 100%. Both fees are required.

A reserved peer skips the evidence (checks 1, 2 and 5). It qualifies when:
- the usable outbound to it is below `AUTO_CHANNEL_OPEN_LOW_OUTBOUND_PCT` of the capacity we have with it, or we have no channel with it at all;
- it is not on cooldown;
- it is not a [swap provider](#swap-providers) the node swaps out through;
- the node's channel size fits the funding wallet and the budget left for it (see below).

Reserved peers are evaluated ahead of the others in each run, so the per-run cap can't crowd them out. Their recommendations show a **reserved** badge on the Routing Management page, and the panel shows what each share has committed this period.

## Lifecycle

Every recommendation is kept. A peer has at most one open recommendation, refreshed from one run to the next while the peer keeps qualifying. Once it is promoted, dismissed or expired it is history and is never reused: the peer gets a new one the next time it qualifies. Its status:

| Status | Meaning |
|---|---|
| **Open** | The peer qualifies on this run's evidence. |
| **Promoted** | A channel open request was created from it. |
| **Dismissed** | An operator dismissed it from the panel. |
| **Expired** | It was open and the peer no longer qualifies. |
| **Failed** | Its request ended Failed or Cancelled, so no channel was ever opened. |

Every run refreshes the open rows whose peer still qualifies, with fresh evidence, and then marks expired the ones it did not refresh. The panel therefore always shows the latest run, and a recommendation leaves it as soon as its peer stops qualifying, for example once the refusals are older than the shortage window.

**History.** The Routing Management page lists the node's past recommendations under the open ones, latest first, in pages of 20: when each stopped being open, the evidence it had, the outcome (opened, in progress, dismissed, failed or expired) and the channel request it created. Nothing is deleted, so a peer whose opens keep failing in Auto mode adds a Failed row per attempt, and a peer that keeps dropping in and out of qualifying adds an Expired row each time.

**Cooldown.** Promoting or dismissing a recommendation suppresses its peer for `AUTO_CHANNEL_OPEN_PEER_COOLDOWN_HOURS`. A promotion whose request was rejected counts as a decision and keeps the cooldown. One whose request failed or was cancelled is marked Failed and releases the peer at once, since the peer never got its channel. While a promoted row's request hasn't finished, the peer gets no new recommendation, whatever the evidence.

## Budget

Each node has a channel open budget: the most it may commit to new channels per refresh period. The period is set per node, by default `AUTO_CHANNEL_OPEN_DEFAULT_BUDGET_REFRESH_HOURS` (30 days), and starts again once it has elapsed.

What counts as committed is the capacity of every channel open request from the node created in the current period, except those cancelled, rejected or failed. That includes opens created by hand, not only the automatic ones. Within a run, every promotion is deducted before the next plan is checked.

**Reserved shares.** Each reserved peer's share of the budget (its percentage) is set aside for it, and the rest is shared by every other peer:
- An ordinary peer can only use the unreserved part.
- A reserved peer uses its own share first, then the unreserved part.
- Committed sats count against the peer the request opens to, so an open made by hand to a reserved peer uses up its share too. Whatever a reserved peer commits beyond its share comes out of the unreserved part.

For example, with a 10 BTC budget and a peer reserved at 30%, other peers can commit at most 7 BTC, and the reserved peer up to 3 BTC on its own share plus whatever the others leave of the 7.

## Settings

**Environment** ([`Constants.cs`](../src/Helpers/Constants.cs)):

| Variable | Default | Meaning |
|---|---|---|
| `AUTO_CHANNEL_OPEN_ENABLED` | `false` | Global switch. `ROUTING_ENGINE_ENABLED` must be on too. |
| `AUTO_CHANNEL_OPEN_LOOKBACK_DAYS` | 7 | Window for earned fees. |
| `AUTO_CHANNEL_OPEN_MIN_EARNED_FEE_SATS` | 50,000 | Minimum fees earned to the peer in that window. |
| `AUTO_CHANNEL_OPEN_SHORTAGE_HOURS` | 6 | Window for refused forwards. |
| `AUTO_CHANNEL_OPEN_MIN_REFUSALS` | 5 | Minimum refused forwards in that window. |
| `AUTO_CHANNEL_OPEN_LOW_OUTBOUND_PCT` | 20 | Usable outbound must be below this share of the capacity with the peer. |
| `AUTO_CHANNEL_OPEN_PEER_COOLDOWN_HOURS` | 6 | Cooldown after a promotion or dismissal. |
| `AUTO_CHANNEL_OPEN_MAX_PLANS_PER_RUN` | 5 | Most recommendations per node per run. |
| `AUTO_CHANNEL_OPEN_DEFAULT_BUDGET_REFRESH_HOURS` | 720 | Budget period when the node sets none. |
| `AUTO_CHANNEL_OPEN_JOB_INTERVAL_MINUTES` | 30 | Job interval; 1 in a dev environment. |
| `LOOP_NODE_PUBKEYS`, `FORTYSWAP_NODE_PUBKEYS`, `SPARK_NODE_PUBKEYS` | see [Swap providers](#swap-providers) | Pubkeys of each swap provider's Lightning nodes, comma-separated. |

**Per node**, on the Nodes page (liquidity management ▸ Automatic Channel Opening):
- **Enable automatic channel opening** and the **mode**.
- **Funding wallet**: the wallet the channels are paid from. Required.
- **Channel size**: the capacity of every recommended channel. Required, at least `MINIMUM_CHANNEL_CAPACITY_SATS`.
- **Budget** and **budget refresh interval**. A budget is required.
- **Reserved peers**: a registered node, a share of the budget and an opening fee (rate and base) for each. See [Reserved peers](#reserved-peers).
- **Dry run**, shared with the fee engine and the rebalancer.

A node without a funding wallet, channel size or budget is skipped, and the job logs why. The Routing Management page shows the size, the budget and what the current period has committed next to the recommendations, and warns when the feature is globally off or the node has no funding wallet.

## Known limitations

- **Refusals are raw HTLCs.** A sender retrying the same payment counts once per attempt, so a single persistent sender can reach the refusal minimum alone.
- **Evidence can be incomplete across downtime.** LND's HTLC event stream is best-effort: events are not persisted and delivery is not guaranteed. Some events may be replayed after restart, but forwards and refusals missed while NodeGuard is down cannot reliably be recovered.
- **Earned fees are gross.** The rule doesn't weigh them against the on-chain cost of opening and closing the channel, or the cost of the capital locked in it.
- **One size for every peer.** The channel doesn't grow with demand. A peer that needs more gets another recommendation once the cooldown has passed and it is short again.
- **The swap-out check doesn't see requests still waiting for signatures.** A promoted open counts towards the node's balance only once LND reports it as pending, so opens promoted in earlier runs and not yet funded are left out.
- **The budget is checked per recommendation.** In Recommendation mode several open recommendations may together exceed the remaining budget, and promoting from the panel doesn't check the budget again. The next run sees what was committed.
- **A reserved peer's channel is invisible until it opens.** The job reads channels from `ListChannels`, which leaves out pending ones. An automatic open holds its peer until it confirms, but an open made by hand to a reserved peer we had no channel with doesn't: the peer looks channel-less, and is recommended again once its cooldown, if any, has passed. Its share still caps what it can be given.
