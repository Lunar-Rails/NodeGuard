/*
 * NodeGuard
 * Copyright (C) 2023  Elenpay
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU Affero General Public License for more details.
 *
 * You should have received a copy of the GNU Affero General Public License
 * along with this program.  If not, see http://www.gnu.org/licenses/.
 *
 */

using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NodeGuard.Data.Models;

namespace NodeGuard.Data.Repositories;

/// <summary>
/// The upsert owns when a peer may be proposed again and which rows survive as history, so these
/// cover those rules rather than the persistence mechanics.
/// </summary>
public class ChannelOpenRecommendationRepositoryTests
{
    private readonly Random _random = new();
    private const int NodeId = 1;
    private const string Peer = "03aaa";

    private (ChannelOpenRecommendationRepository sut, ApplicationDbContext seed) SetupDb()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(databaseName: "ChannelOpenRec" + _random.Next())
            .Options;

        var factory = new Mock<IDbContextFactory<ApplicationDbContext>>();
        factory.Setup(x => x.CreateDbContext()).Returns(() => new ApplicationDbContext(options));
        factory.Setup(x => x.CreateDbContextAsync(default)).ReturnsAsync(() => new ApplicationDbContext(options));

        var logger = new Mock<ILogger<ChannelOpenRecommendationRepository>>();

        return (new ChannelOpenRecommendationRepository(factory.Object, logger.Object), new ApplicationDbContext(options));
    }

    private static ChannelOpenRecommendation Stored(
        ChannelOpenRecommendationStatus status,
        int? requestId = null,
        string? dismissReason = null)
        => new()
        {
            NodeId = NodeId,
            PeerPubKey = Peer,
            SuggestedCapacitySats = 1_000_000,
            Status = status,
            ChannelOperationRequestId = requestId,
            DismissReason = dismissReason,
            LastEvidenceAt = DateTimeOffset.UtcNow.AddHours(-2)
        };

    /// <summary>A freshly planned row for the same peer, distinguishable by its capacity.</summary>
    private static ChannelOpenRecommendation Plan()
        => new()
        {
            NodeId = NodeId,
            PeerPubKey = Peer,
            SuggestedCapacitySats = 4_000_000,
            Refusals = 7,
            Status = ChannelOpenRecommendationStatus.Open,
            LastEvidenceAt = DateTimeOffset.UtcNow
        };

    [Fact]
    public async Task Upsert_ExpiredRow_IsKeptAndANewRowOpened()
    {
        var (sut, seed) = SetupDb();
        seed.ChannelOpenRecommendations.Add(Stored(ChannelOpenRecommendationStatus.Expired));
        await seed.SaveChangesAsync();

        var (persisted, error) = await sut.Upsert(Plan());

        error.Should().BeNull();
        persisted!.Status.Should().Be(ChannelOpenRecommendationStatus.Open);
        persisted.SuggestedCapacitySats.Should().Be(4_000_000);
        persisted.Refusals.Should().Be(7);

        // It was shown and nobody acted on it; that is history too, with the evidence it had.
        var expired = await seed.ChannelOpenRecommendations.AsNoTracking()
            .SingleAsync(x => x.Id != persisted.Id);
        expired.Status.Should().Be(ChannelOpenRecommendationStatus.Expired);
        expired.SuggestedCapacitySats.Should().Be(1_000_000);
    }

    [Fact]
    public async Task Upsert_OpenRow_IsRefreshedInPlace()
    {
        var (sut, seed) = SetupDb();
        seed.ChannelOpenRecommendations.Add(Stored(ChannelOpenRecommendationStatus.Open));
        await seed.SaveChangesAsync();

        var (persisted, error) = await sut.Upsert(Plan());

        // One row per stretch of qualifying, not one per run.
        error.Should().BeNull();
        persisted!.SuggestedCapacitySats.Should().Be(4_000_000);
        (await seed.ChannelOpenRecommendations.AsNoTracking().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Upsert_DismissedRow_IsKeptAndANewRowOpened()
    {
        var (sut, seed) = SetupDb();
        seed.ChannelOpenRecommendations.Add(
            Stored(ChannelOpenRecommendationStatus.Dismissed, dismissReason: "not now"));
        await seed.SaveChangesAsync();

        // Only a peer already past its cooldown reaches the upsert, so a dismissal is a suppression
        // and not a permanent exclusion.
        var (persisted, error) = await sut.Upsert(Plan());

        error.Should().BeNull();
        persisted!.Status.Should().Be(ChannelOpenRecommendationStatus.Open);
        persisted.DismissReason.Should().BeNull();
        persisted.SuggestedCapacitySats.Should().Be(4_000_000);

        var dismissed = await seed.ChannelOpenRecommendations.AsNoTracking()
            .SingleAsync(x => x.Id != persisted.Id);
        dismissed.Status.Should().Be(ChannelOpenRecommendationStatus.Dismissed);
        dismissed.DismissReason.Should().Be("not now");
        dismissed.SuggestedCapacitySats.Should().Be(1_000_000);
    }

    [Theory]
    [InlineData(ChannelOpenRecommendationStatus.Dismissed)]
    [InlineData(ChannelOpenRecommendationStatus.Promoted)]
    public async Task Upsert_RowDecidedInsideTheCooldown_IsLeftUntouchedAndNoRowOpened(
        ChannelOpenRecommendationStatus decided)
    {
        var (sut, seed) = SetupDb();
        var stored = Stored(decided);
        stored.UpdateDatetime = DateTimeOffset.UtcNow.AddMinutes(-5);
        seed.ChannelOpenRecommendations.Add(stored);
        await seed.SaveChangesAsync();

        // The job planned on cooldowns read before this decision, so the upsert is where it shows.
        var (persisted, error) = await sut.Upsert(Plan());

        error.Should().BeNull();
        persisted!.Status.Should().Be(decided);
        persisted.SuggestedCapacitySats.Should().Be(1_000_000);
        (await seed.ChannelOpenRecommendations.AsNoTracking().CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Upsert_FailedRow_IsKeptAndANewRowOpened()
    {
        var (sut, seed) = SetupDb();
        seed.ChannelOpenRecommendations.Add(
            Stored(ChannelOpenRecommendationStatus.Failed, requestId: 55));
        await seed.SaveChangesAsync();

        var (persisted, error) = await sut.Upsert(Plan());

        // The peer never got the channel and carries no cooldown, so the next run that still sees the
        // demand must be able to propose it again.
        error.Should().BeNull();
        persisted!.Status.Should().Be(ChannelOpenRecommendationStatus.Open);
        persisted.SuggestedCapacitySats.Should().Be(4_000_000);
        persisted.ChannelOperationRequestId.Should().BeNull();

        var failed = await seed.ChannelOpenRecommendations.AsNoTracking()
            .SingleAsync(x => x.Id != persisted.Id);
        failed.Status.Should().Be(ChannelOpenRecommendationStatus.Failed);
        failed.ChannelOperationRequestId.Should().Be(55);
    }

    [Fact]
    public async Task Upsert_PeerWithHistoryAndAnOpenRow_RefreshesTheOpenRow()
    {
        var (sut, seed) = SetupDb();
        seed.ChannelOpenRecommendations.Add(
            Stored(ChannelOpenRecommendationStatus.Dismissed, dismissReason: "not now"));
        await seed.SaveChangesAsync();
        seed.ChannelOpenRecommendations.Add(Stored(ChannelOpenRecommendationStatus.Open));
        await seed.SaveChangesAsync();

        var (persisted, error) = await sut.Upsert(Plan());

        // A third row here would break the one-open-row-per-peer index in Postgres.
        error.Should().BeNull();
        persisted!.Status.Should().Be(ChannelOpenRecommendationStatus.Open);
        var statuses = await seed.ChannelOpenRecommendations.AsNoTracking().Select(x => x.Status).ToListAsync();
        statuses.Should().BeEquivalentTo(new[]
        {
            ChannelOpenRecommendationStatus.Dismissed, ChannelOpenRecommendationStatus.Open
        });
    }

    [Fact]
    public async Task Upsert_PromotedRowWhoseOpenIsStillUnresolved_IsLeftUntouched()
    {
        var (sut, seed) = SetupDb();
        seed.ChannelOperationRequests.Add(new ChannelOperationRequest
        {
            Id = 55,
            RequestType = OperationRequestType.Open,
            Status = ChannelOperationRequestStatus.Pending
        });
        seed.ChannelOpenRecommendations.Add(Stored(ChannelOpenRecommendationStatus.Promoted, requestId: 55));
        await seed.SaveChangesAsync();

        var (persisted, error) = await sut.Upsert(Plan());

        error.Should().BeNull();
        persisted!.Status.Should().Be(ChannelOpenRecommendationStatus.Promoted);
        persisted.SuggestedCapacitySats.Should().Be(1_000_000);
        persisted.ChannelOperationRequestId.Should().Be(55);
    }

    [Theory]
    [InlineData(ChannelOperationRequestStatus.OnChainConfirmed)]
    [InlineData(ChannelOperationRequestStatus.Failed)]
    [InlineData(ChannelOperationRequestStatus.Cancelled)]
    [InlineData(ChannelOperationRequestStatus.Rejected)]
    public async Task Upsert_PromotedRowWhoseOpenResolved_IsKeptWithItsRequestAndANewRowOpened(
        ChannelOperationRequestStatus resolved)
    {
        var (sut, seed) = SetupDb();
        seed.ChannelOperationRequests.Add(new ChannelOperationRequest
        {
            Id = 55,
            RequestType = OperationRequestType.Open,
            Status = resolved
        });
        seed.ChannelOpenRecommendations.Add(Stored(ChannelOpenRecommendationStatus.Promoted, requestId: 55));
        await seed.SaveChangesAsync();

        var (persisted, error) = await sut.Upsert(Plan());

        error.Should().BeNull();
        persisted!.Status.Should().Be(ChannelOpenRecommendationStatus.Open);
        persisted.SuggestedCapacitySats.Should().Be(4_000_000);
        persisted.ChannelOperationRequestId.Should().BeNull();

        var promoted = await seed.ChannelOpenRecommendations.AsNoTracking()
            .SingleAsync(x => x.Id != persisted.Id);
        promoted.Status.Should().Be(ChannelOpenRecommendationStatus.Promoted);
        promoted.ChannelOperationRequestId.Should().Be(55);
    }

    [Fact]
    public async Task Upsert_NoRowForThePeer_Inserts()
    {
        var (sut, _) = SetupDb();

        var (persisted, error) = await sut.Upsert(Plan());

        error.Should().BeNull();
        persisted!.Status.Should().Be(ChannelOpenRecommendationStatus.Open);
        persisted.PeerPubKey.Should().Be(Peer);
    }

    /// <summary>A stored row for an arbitrary node and peer, for the queries that span several of both.</summary>
    private static ChannelOpenRecommendation Row(
        int nodeId, string peer, ChannelOpenRecommendationStatus status,
        long earnedFeeSats = 0, DateTimeOffset? updatedAt = null)
        => new()
        {
            NodeId = nodeId,
            PeerPubKey = peer,
            Status = status,
            EarnedFeeSats = earnedFeeSats,
            SuggestedCapacitySats = 1_000_000,
            UpdateDatetime = updatedAt ?? DateTimeOffset.UtcNow,
            LastEvidenceAt = DateTimeOffset.UtcNow
        };

    [Fact]
    public async Task GetOpenByNode_ReturnsOnlyThatNodesOpenRows_RichestFirst()
    {
        var (sut, seed) = SetupDb();
        seed.ChannelOpenRecommendations.AddRange(
            Row(NodeId, "03low", ChannelOpenRecommendationStatus.Open, earnedFeeSats: 10),
            Row(NodeId, "03high", ChannelOpenRecommendationStatus.Open, earnedFeeSats: 900),
            Row(NodeId, "03mid", ChannelOpenRecommendationStatus.Open, earnedFeeSats: 300),
            Row(NodeId, "03promoted", ChannelOpenRecommendationStatus.Promoted, earnedFeeSats: 5000),
            Row(NodeId, "03dismissed", ChannelOpenRecommendationStatus.Dismissed, earnedFeeSats: 5000),
            Row(NodeId, "03expired", ChannelOpenRecommendationStatus.Expired, earnedFeeSats: 5000),
            Row(2, "03otherNode", ChannelOpenRecommendationStatus.Open, earnedFeeSats: 5000));
        await seed.SaveChangesAsync();

        var result = await sut.GetOpenByNode(NodeId);

        // A limited budget is spent down this list, so the ordering decides which peer gets funded.
        result.Select(x => x.PeerPubKey).Should().Equal("03high", "03mid", "03low");
    }

    [Fact]
    public async Task GetOpenByNode_NoOpenRows_ReturnsEmpty()
    {
        var (sut, seed) = SetupDb();
        seed.ChannelOpenRecommendations.Add(Stored(ChannelOpenRecommendationStatus.Promoted));
        await seed.SaveChangesAsync();

        var result = await sut.GetOpenByNode(NodeId);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetLastDecisionByPeer_ReturnsEachPeersDecisionTimeForThatNodeOnly()
    {
        var (sut, seed) = SetupDb();
        var now = DateTimeOffset.UtcNow;

        seed.ChannelOpenRecommendations.AddRange(
            Row(NodeId, "03a", ChannelOpenRecommendationStatus.Dismissed, updatedAt: now.AddDays(-1)),
            Row(NodeId, "03b", ChannelOpenRecommendationStatus.Promoted, updatedAt: now.AddDays(-4)),
            Row(2, "03c", ChannelOpenRecommendationStatus.Promoted, updatedAt: now));
        await seed.SaveChangesAsync();

        var result = await sut.GetLastDecisionByPeer(NodeId);

        result.Should().BeEquivalentTo(new Dictionary<string, DateTimeOffset>
        {
            ["03a"] = now.AddDays(-1),
            ["03b"] = now.AddDays(-4),
        });
    }

    [Fact]
    public async Task GetLastDecisionByPeer_SeveralDecisionsOnOnePeer_ReturnsTheLatest()
    {
        var (sut, seed) = SetupDb();
        var now = DateTimeOffset.UtcNow;

        seed.ChannelOpenRecommendations.AddRange(
            Row(NodeId, Peer, ChannelOpenRecommendationStatus.Promoted, updatedAt: now.AddDays(-9)),
            Row(NodeId, Peer, ChannelOpenRecommendationStatus.Dismissed, updatedAt: now.AddHours(-1)),
            Row(NodeId, Peer, ChannelOpenRecommendationStatus.Dismissed, updatedAt: now.AddDays(-3)));
        await seed.SaveChangesAsync();

        var result = await sut.GetLastDecisionByPeer(NodeId);

        // An older decision winning would end the cooldown early and re-propose the peer.
        result.Should().BeEquivalentTo(new Dictionary<string, DateTimeOffset> { [Peer] = now.AddHours(-1) });
    }

    [Fact]
    public async Task GetHistoryByNode_ReturnsThatNodesPastRows_LatestFirst()
    {
        var (sut, seed) = SetupDb();
        var now = DateTimeOffset.UtcNow;
        seed.ChannelOperationRequests.Add(new ChannelOperationRequest
        {
            Id = 55,
            RequestType = OperationRequestType.Open,
            Status = ChannelOperationRequestStatus.OnChainConfirmed
        });
        var promoted = Row(NodeId, "03promoted", ChannelOpenRecommendationStatus.Promoted, updatedAt: now.AddDays(-2));
        promoted.ChannelOperationRequestId = 55;
        seed.ChannelOpenRecommendations.AddRange(
            promoted,
            Row(NodeId, "03failed", ChannelOpenRecommendationStatus.Failed, updatedAt: now.AddDays(-3)),
            Row(NodeId, "03dismissed", ChannelOpenRecommendationStatus.Dismissed, updatedAt: now.AddDays(-1)),
            Row(NodeId, "03open", ChannelOpenRecommendationStatus.Open, updatedAt: now),
            Row(NodeId, "03expired", ChannelOpenRecommendationStatus.Expired, updatedAt: now.AddDays(-4)),
            Row(2, "03otherNode", ChannelOpenRecommendationStatus.Promoted, updatedAt: now));
        await seed.SaveChangesAsync();

        var (result, total) = await sut.GetHistoryByNode(NodeId, skip: 0, take: 10);

        total.Should().Be(4);

        result.Select(x => x.PeerPubKey).Should().Equal("03dismissed", "03promoted", "03failed", "03expired");
        result[1].ChannelOperationRequest!.Status.Should().Be(ChannelOperationRequestStatus.OnChainConfirmed);
    }

    [Fact]
    public async Task GetHistoryByNode_SecondPage_SkipsTheLatestAndStillCountsEveryRow()
    {
        var (sut, seed) = SetupDb();
        var now = DateTimeOffset.UtcNow;
        seed.ChannelOpenRecommendations.AddRange(
            Row(NodeId, "03old", ChannelOpenRecommendationStatus.Dismissed, updatedAt: now.AddDays(-3)),
            Row(NodeId, "03new", ChannelOpenRecommendationStatus.Dismissed, updatedAt: now.AddDays(-1)),
            Row(NodeId, "03mid", ChannelOpenRecommendationStatus.Failed, updatedAt: now.AddDays(-2)));
        await seed.SaveChangesAsync();

        var (firstPage, _) = await sut.GetHistoryByNode(NodeId, skip: 0, take: 2);
        var (secondPage, total) = await sut.GetHistoryByNode(NodeId, skip: 2, take: 2);

        firstPage.Select(x => x.PeerPubKey).Should().Equal("03new", "03mid");
        secondPage.Select(x => x.PeerPubKey).Should().Equal("03old");
        total.Should().Be(3);
    }

    [Fact]
    public async Task GetLastDecisionByPeer_IgnoresOpenAndExpiredRows()
    {
        var (sut, seed) = SetupDb();
        seed.ChannelOpenRecommendations.AddRange(
            Row(NodeId, "03open", ChannelOpenRecommendationStatus.Open),
            Row(NodeId, "03expired", ChannelOpenRecommendationStatus.Expired));
        await seed.SaveChangesAsync();

        var result = await sut.GetLastDecisionByPeer(NodeId);

        // Neither is an operator decision. An expired row counting here would put its peer in a
        // cooldown nobody asked for, and the demand would stay unproposed for the whole window.
        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetLastDecisionByPeer_IgnoresFailedRows()
    {
        var (sut, seed) = SetupDb();
        seed.ChannelOpenRecommendations.Add(Row(NodeId, Peer, ChannelOpenRecommendationStatus.Failed));
        await seed.SaveChangesAsync();

        var result = await sut.GetLastDecisionByPeer(NodeId);

        // The whole point of the status: a promotion that produced no channel must not suppress the
        // peer, or the demand behind it goes unserved for the length of the cooldown.
        result.Should().BeEmpty();
    }

    [Theory]
    [InlineData(ChannelOperationRequestStatus.Failed)]
    [InlineData(ChannelOperationRequestStatus.Cancelled)]
    public async Task FailUnrealizedPromotions_PromotedRowWhoseChannelNeverOpened_IsMarkedFailed(
        ChannelOperationRequestStatus unrealized)
    {
        var (sut, seed) = SetupDb();
        seed.ChannelOperationRequests.Add(new ChannelOperationRequest
        {
            Id = 55,
            RequestType = OperationRequestType.Open,
            Status = unrealized
        });
        seed.ChannelOpenRecommendations.Add(Stored(ChannelOpenRecommendationStatus.Promoted, requestId: 55));
        await seed.SaveChangesAsync();

        var count = await sut.FailUnrealizedPromotions(NodeId);

        count.Should().Be(1);
        var stored = await seed.ChannelOpenRecommendations.AsNoTracking().SingleAsync();
        stored.Status.Should().Be(ChannelOpenRecommendationStatus.Failed);
    }

    [Theory]
    [InlineData(ChannelOperationRequestStatus.Pending)]
    [InlineData(ChannelOperationRequestStatus.OnChainConfirmationPending)]
    [InlineData(ChannelOperationRequestStatus.OnChainConfirmed)]
    public async Task FailUnrealizedPromotions_PromotedRowWhoseOpenIsLiveOrDone_StaysPromoted(
        ChannelOperationRequestStatus kept)
    {
        var (sut, seed) = SetupDb();
        seed.ChannelOperationRequests.Add(new ChannelOperationRequest
        {
            Id = 55,
            RequestType = OperationRequestType.Open,
            Status = kept
        });
        seed.ChannelOpenRecommendations.Add(Stored(ChannelOpenRecommendationStatus.Promoted, requestId: 55));
        await seed.SaveChangesAsync();

        var count = await sut.FailUnrealizedPromotions(NodeId);

        // An open still on its way keeps its peer suppressed so the run cannot double the intent.
        count.Should().Be(0);
        var stored = await seed.ChannelOpenRecommendations.AsNoTracking().SingleAsync();
        stored.Status.Should().Be(ChannelOpenRecommendationStatus.Promoted);
    }

    [Fact]
    public async Task FailUnrealizedPromotions_RequestRejectedLongAfterThePromotion_DismissesTheRowFromNow()
    {
        var (sut, seed) = SetupDb();
        var now = DateTimeOffset.UtcNow;
        seed.ChannelOperationRequests.Add(new ChannelOperationRequest
        {
            Id = 55,
            RequestType = OperationRequestType.Open,
            Status = ChannelOperationRequestStatus.Rejected
        });
        // Promoted two days ago, well past any cooldown counted from the promotion.
        var promoted = Row(NodeId, Peer, ChannelOpenRecommendationStatus.Promoted, updatedAt: now.AddDays(-2));
        promoted.ChannelOperationRequestId = 55;
        seed.ChannelOpenRecommendations.Add(promoted);
        await seed.SaveChangesAsync();

        var count = await sut.FailUnrealizedPromotions(NodeId);

        // Not a failure: a rejection is an operator turning the peer down, like a dismissal.
        count.Should().Be(0);
        var stored = await seed.ChannelOpenRecommendations.AsNoTracking().SingleAsync();
        stored.Status.Should().Be(ChannelOpenRecommendationStatus.Dismissed);
        stored.DismissReason.Should().Be("Channel open request rejected");

        // The cooldown must run from the rejection, or the peer is proposed again on the next run.
        var lastDecision = await sut.GetLastDecisionByPeer(NodeId);
        lastDecision[Peer].Should().BeOnOrAfter(now);
    }

    [Fact]
    public async Task FailUnrealizedPromotions_LeavesOtherNodesAndUnpromotedRowsAlone()
    {
        var (sut, seed) = SetupDb();
        seed.ChannelOperationRequests.Add(new ChannelOperationRequest
        {
            Id = 55,
            RequestType = OperationRequestType.Open,
            Status = ChannelOperationRequestStatus.Failed
        });
        var otherNodesRow = Row(2, "03otherNode", ChannelOpenRecommendationStatus.Promoted);
        otherNodesRow.ChannelOperationRequestId = 55;
        seed.ChannelOpenRecommendations.AddRange(
            otherNodesRow,
            Row(NodeId, "03dismissed", ChannelOpenRecommendationStatus.Dismissed),
            Row(NodeId, "03open", ChannelOpenRecommendationStatus.Open));
        await seed.SaveChangesAsync();

        var count = await sut.FailUnrealizedPromotions(NodeId);

        count.Should().Be(0);
        var statuses = await seed.ChannelOpenRecommendations.AsNoTracking()
            .ToDictionaryAsync(x => x.PeerPubKey, x => x.Status);
        statuses["03otherNode"].Should().Be(ChannelOpenRecommendationStatus.Promoted);
        statuses["03dismissed"].Should().Be(ChannelOpenRecommendationStatus.Dismissed);
        statuses["03open"].Should().Be(ChannelOpenRecommendationStatus.Open);
    }
}
