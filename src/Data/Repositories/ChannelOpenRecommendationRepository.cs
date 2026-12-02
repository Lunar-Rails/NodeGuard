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

using Microsoft.EntityFrameworkCore;
using NodeGuard.Data.Models;
using NodeGuard.Data.Repositories.Interfaces;

namespace NodeGuard.Data.Repositories;

public class ChannelOpenRecommendationRepository : IChannelOpenRecommendationRepository
{
    private readonly IDbContextFactory<ApplicationDbContext> _dbContextFactory;
    private readonly ILogger<ChannelOpenRecommendationRepository> _logger;

    public ChannelOpenRecommendationRepository(IDbContextFactory<ApplicationDbContext> dbContextFactory,
        ILogger<ChannelOpenRecommendationRepository> logger)
    {
        _dbContextFactory = dbContextFactory;
        _logger = logger;
    }

    public async Task<ChannelOpenRecommendation?> GetById(int id)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();

        return await context.ChannelOpenRecommendations
            .Include(x => x.Node)
            .Include(x => x.ChannelOperationRequest)
            .FirstOrDefaultAsync(x => x.Id == id);
    }

    public async Task<List<ChannelOpenRecommendation>> GetOpenByNode(int nodeId)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();

        return await context.ChannelOpenRecommendations
            .Where(x => x.NodeId == nodeId && x.Status == ChannelOpenRecommendationStatus.Open)
            .OrderByDescending(x => x.IsReservedPeer)
            .ThenByDescending(x => x.EarnedFeeSats)
            .ToListAsync();
    }

    public async Task<(List<ChannelOpenRecommendation> Rows, int Total)> GetHistoryByNode(int nodeId, int skip, int take)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();

        var history = context.ChannelOpenRecommendations
            .Where(x => x.NodeId == nodeId && x.Status != ChannelOpenRecommendationStatus.Open);

        var total = await history.CountAsync();

        // Id breaks ties, so rows closed in the same instant keep one order from page to page.
        var rows = await history
            .Include(x => x.ChannelOperationRequest)
            .OrderByDescending(x => x.UpdateDatetime)
            .ThenByDescending(x => x.Id)
            .Skip(skip)
            .Take(take)
            .ToListAsync();

        return (rows, total);
    }

    public async Task<(ChannelOpenRecommendation? Persisted, string? Error)> Upsert(ChannelOpenRecommendation recommendation)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();

        try
        {
            // A row is only added once the peer's previous one stopped being open, so the latest is the live one.
            var latest = await context.ChannelOpenRecommendations
                .Include(x => x.ChannelOperationRequest)
                .Where(x => x.NodeId == recommendation.NodeId
                            && x.PeerPubKey == recommendation.PeerPubKey)
                .OrderByDescending(x => x.Id)
                .FirstOrDefaultAsync();

            if (latest is { Status: ChannelOpenRecommendationStatus.Open })
            {
                // Locked and read again: an operator may have decided the row since the read above, and
                // a decided row is history that keeps the evidence it was decided on.
                await using var transaction = context.Database.IsRelational()
                    ? await context.Database.BeginTransactionAsync()
                    : null;
                if (transaction != null)
                {
                    await context.Database.ExecuteSqlAsync(
                        $"SELECT 1 FROM \"ChannelOpenRecommendations\" WHERE \"Id\" = {latest.Id} FOR UPDATE");
                    await context.Entry(latest).ReloadAsync();
                }

                if (latest.Status == ChannelOpenRecommendationStatus.Open)
                {
                    CopyEvidence(from: recommendation, to: latest);
                    latest.SetUpdateDatetime();
                    await context.SaveChangesAsync();
                }

                if (transaction != null)
                {
                    await transaction.CommitAsync();
                }

                return (latest, null);
            }

            // A promotion whose channel open has not resolved yet holds the row back.
            if (latest is { Status: ChannelOpenRecommendationStatus.Promoted, ChannelOperationRequest.IsFinalized: false })
            {
                return (latest, null);
            }

            // The plan was made on cooldowns read at the start of the run: a decision taken since then
            // is only visible here, and it holds the row back too.
            var cooldownCutoff = DateTimeOffset.UtcNow.AddHours(-Constants.AUTO_CHANNEL_OPEN_PEER_COOLDOWN_HOURS);
            if (latest is { Status: ChannelOpenRecommendationStatus.Promoted or ChannelOpenRecommendationStatus.Dismissed }
                && latest.UpdateDatetime > cooldownCutoff)
            {
                return (latest, null);
            }

            // Past rows stay as history. Insert via FK only — never let the Node nav try to
            // insert/attach a Node.
            recommendation.Node = null;
            recommendation.SetCreationDatetime();
            recommendation.SetUpdateDatetime();
            await context.ChannelOpenRecommendations.AddAsync(recommendation);
            await context.SaveChangesAsync();

            return (recommendation, null);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error upserting channel open recommendation for node {NodeId} peer {Peer}",
                recommendation.NodeId, recommendation.PeerPubKey);
            return (null, e.Message);
        }
    }

    /// <summary>
    /// Identity, lifecycle and the promotion link belong to the stored row and are deliberately not
    /// copied.
    /// </summary>
    private static void CopyEvidence(ChannelOpenRecommendation from, ChannelOpenRecommendation to)
    {
        to.EarnedFeeSats = from.EarnedFeeSats;
        to.SettledOutSats = from.SettledOutSats;
        to.Refusals = from.Refusals;
        to.UsableLocalSats = from.UsableLocalSats;
        to.PeerCapacitySats = from.PeerCapacitySats;
        to.SuggestedCapacitySats = from.SuggestedCapacitySats;
        to.InheritedFeeRatePpm = from.InheritedFeeRatePpm;
        to.InheritedBaseFeeMsat = from.InheritedBaseFeeMsat;
        to.IsReservedPeer = from.IsReservedPeer;
        to.LastEvidenceAt = from.LastEvidenceAt;
    }

    public async Task<(bool, string?)> UpdateIfStatus(ChannelOpenRecommendation recommendation,
        ChannelOpenRecommendationStatus expectedStatus)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();

        try
        {
            recommendation.SetUpdateDatetime();

            // One statement: of two callers that both read the row in the expected status, only one matches.
            var updated = await context.ChannelOpenRecommendations
                .Where(x => x.Id == recommendation.Id && x.Status == expectedStatus)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.Status, recommendation.Status)
                    .SetProperty(x => x.ChannelOperationRequestId, recommendation.ChannelOperationRequestId)
                    .SetProperty(x => x.DismissReason, recommendation.DismissReason)
                    .SetProperty(x => x.UpdateDatetime, recommendation.UpdateDatetime));

            return updated == 1
                ? (true, null)
                : (false, $"Recommendation is no longer {expectedStatus}");
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error updating channel open recommendation {Id}", recommendation.Id);
            return (false, e.Message);
        }
    }

    public async Task<int> ExpireOpen(int nodeId, DateTimeOffset notSeenSince)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();

        return await context.ChannelOpenRecommendations
            .Where(x => x.NodeId == nodeId
                        && x.Status == ChannelOpenRecommendationStatus.Open
                        && x.LastEvidenceAt < notSeenSince)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, ChannelOpenRecommendationStatus.Expired)
                .SetProperty(x => x.UpdateDatetime, DateTimeOffset.UtcNow));
    }

    public async Task<int> FailUnrealizedPromotions(int nodeId)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();

        var unrealized = await context.ChannelOpenRecommendations
            .Include(x => x.ChannelOperationRequest)
            .Where(x => x.NodeId == nodeId
                        && x.Status == ChannelOpenRecommendationStatus.Promoted
                        && x.ChannelOperationRequest != null
                        && (x.ChannelOperationRequest.Status == ChannelOperationRequestStatus.Failed
                            || x.ChannelOperationRequest.Status == ChannelOperationRequestStatus.Cancelled
                            || x.ChannelOperationRequest.Status == ChannelOperationRequestStatus.Rejected))
            .ToListAsync();

        if (unrealized.Count == 0)
        {
            return 0;
        }

        var failed = 0;
        foreach (var recommendation in unrealized)
        {
            // Rejected is an operator turning the peer down, so it becomes a dismissal dated now: the
            // cooldown then runs from the rejection, however long after the promotion it came.
            if (recommendation.ChannelOperationRequest!.Status == ChannelOperationRequestStatus.Rejected)
            {
                recommendation.Status = ChannelOpenRecommendationStatus.Dismissed;
                recommendation.DismissReason = "Channel open request rejected";
            }
            else
            {
                recommendation.Status = ChannelOpenRecommendationStatus.Failed;
                failed++;
            }

            recommendation.SetUpdateDatetime();
        }

        await context.SaveChangesAsync();

        return failed;
    }

    public async Task<Dictionary<string, DateTimeOffset>> GetLastDecisionByPeer(int nodeId)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync();

        return await context.ChannelOpenRecommendations
            .Where(x => x.NodeId == nodeId
                        && (x.Status == ChannelOpenRecommendationStatus.Promoted
                            || x.Status == ChannelOpenRecommendationStatus.Dismissed))
            .GroupBy(x => x.PeerPubKey)
            .Select(g => new { PeerPubKey = g.Key, LastDecision = g.Max(x => x.UpdateDatetime) })
            .ToDictionaryAsync(x => x.PeerPubKey, x => x.LastDecision);
    }
}
