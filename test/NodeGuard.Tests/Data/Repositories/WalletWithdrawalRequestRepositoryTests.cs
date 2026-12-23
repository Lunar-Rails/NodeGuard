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

using AutoMapper;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NodeGuard.Automapper;
using NodeGuard.Data.Models;
using NodeGuard.Services;
using NSubstitute;

namespace NodeGuard.Data.Repositories;

public class WalletWithdrawalRequestRepositoryTests
{
    private const string Reference = "store-settlement-1";
    private const int WalletId = 3;
    private const string TxId = "4f7c3a1b2d5e6f708192a3b4c5d6e7f8091a2b3c4d5e6f708192a3b4c5d6e7f8";

    private readonly DbContextOptions<ApplicationDbContext> _options = new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase("WalletWithdrawalRequestRepositoryTests" + Guid.NewGuid())
        .Options;
    private readonly IWithdrawalEventPublisher _publisher = Substitute.For<IWithdrawalEventPublisher>();
    private readonly WalletWithdrawalRequestRepository _repository;

    public WalletWithdrawalRequestRepositoryTests()
    {
        var factory = Substitute.For<IDbContextFactory<ApplicationDbContext>>();
        factory.CreateDbContext().Returns(_ => new ApplicationDbContext(_options));
        factory.CreateDbContextAsync(Arg.Any<CancellationToken>()).Returns(_ => new ApplicationDbContext(_options));
        var mapper = new MapperConfiguration(config => { config.AddProfile<MapperProfile>(); }).CreateMapper();

        _repository = new WalletWithdrawalRequestRepository(
            new Repository<WalletWithdrawalRequest>(NullLogger<WalletWithdrawalRequest>.Instance),
            NullLogger<WalletWithdrawalRequestRepository>.Instance,
            factory,
            mapper,
            notificationService: null!,
            Substitute.For<INBXplorerService>(),
            _publisher);
    }

    private WalletWithdrawalRequest Seed(WalletWithdrawalRequestStatus status, string? txId = null)
    {
        using var context = new ApplicationDbContext(_options);
        var request = new WalletWithdrawalRequest
        {
            Description = "event diff",
            WalletId = WalletId,
            Status = status,
            TxId = txId,
        };
        context.WalletWithdrawalRequests.Add(request);
        context.SaveChanges();
        context.Entry(request).State = EntityState.Detached;
        return request;
    }

    [Fact]
    public void Update_ReadsTheStateBeforeTheWriteAndPublishesItAfter()
    {
        var request = Seed(WalletWithdrawalRequestStatus.FinalizingPSBT);
        var before = new WithdrawalStateBeforeUpdate(WalletId, request.Id, WalletWithdrawalRequestStatus.FinalizingPSBT, null);
        WalletWithdrawalRequestStatus? storedWhenRead = null;
        _publisher.ReadBeforeUpdate(request).Returns(_ =>
        {
            using var context = new ApplicationDbContext(_options);
            storedWhenRead = context.WalletWithdrawalRequests.AsNoTracking().Single(x => x.Id == request.Id).Status;
            return before;
        });

        request.Status = WalletWithdrawalRequestStatus.OnChainConfirmationPending;
        request.TxId = TxId;
        var (ok, _) = _repository.Update(request);

        ok.Should().BeTrue();
        storedWhenRead.Should().Be(WalletWithdrawalRequestStatus.FinalizingPSBT, "the state is read before the write");
        _publisher.Received(1).PublishUpdated(before, request);
    }

    [Fact]
    public void Update_LeavesTheSubscriberCheckToThePublisher()
    {
        var request = Seed(WalletWithdrawalRequestStatus.OnChainConfirmationPending, TxId);
        _publisher.ReadBeforeUpdate(request).Returns((WithdrawalStateBeforeUpdate?)null);

        request.Status = WalletWithdrawalRequestStatus.OnChainConfirmed;
        _repository.Update(request).Item1.Should().BeTrue();

        _publisher.Received(1).ReadBeforeUpdate(request);
        _publisher.Received(1).PublishUpdated(null, request);
    }

    [Fact]
    public void Update_FailedWrite_PublishesNothing()
    {
        var missing = new WalletWithdrawalRequest
        {
            Id = 9999,
            Description = "never saved",
            WalletId = WalletId,
            Status = WalletWithdrawalRequestStatus.Cancelled
        };
        _publisher.ReadBeforeUpdate(missing)
            .Returns(new WithdrawalStateBeforeUpdate(WalletId, missing.Id, WalletWithdrawalRequestStatus.Pending, null));

        _repository.Update(missing).Item1.Should().BeFalse();

        _publisher.DidNotReceiveWithAnyArgs().PublishUpdated(default, default!);
    }

    private async Task<WalletWithdrawalRequestRepository> SeedAsync(params WalletWithdrawalRequest[] requests)
    {
        await using var context = new ApplicationDbContext(_options);
        await context.WalletWithdrawalRequests.AddRangeAsync(requests);
        await context.SaveChangesAsync();
        return _repository;
    }

    private static WalletWithdrawalRequest Request(int id, WalletWithdrawalRequestStatus status, int? replaces = null,
        string reference = Reference) => new()
    {
        Id = id,
        Description = "reference id test",
        ReferenceId = reference,
        Status = status,
        BumpingWalletWithdrawalRequestId = replaces,
    };

    // ---- GetByReferenceIds ---------------------------------------------------------------------------------------

    [Fact]
    public async Task GetByReferenceIds_ReturnsEveryRequestOfTheChainOldestFirst()
    {
        var repository = await SeedAsync(
            Request(3, WalletWithdrawalRequestStatus.Failed, replaces: 2),
            Request(1, WalletWithdrawalRequestStatus.OnChainConfirmed),
            Request(2, WalletWithdrawalRequestStatus.Failed, replaces: 1),
            Request(4, WalletWithdrawalRequestStatus.OnChainConfirmationPending, reference: "other"));

        var result = await repository.GetByReferenceIds(new List<string> { Reference });

        result.Select(r => r.Id).Should().Equal(new[] { 1, 2, 3 },
            "the original and each of its replacements carry the reference id; the caller sees what happened to each");
    }

    [Fact]
    public async Task GetByReferenceIds_SeveralReferences_ReturnsAllOfEach()
    {
        var repository = await SeedAsync(
            Request(1, WalletWithdrawalRequestStatus.OnChainConfirmed, reference: "a"),
            Request(2, WalletWithdrawalRequestStatus.Failed, replaces: 1, reference: "a"),
            Request(3, WalletWithdrawalRequestStatus.OnChainConfirmationPending, reference: "b"),
            Request(4, WalletWithdrawalRequestStatus.Pending, reference: "c"));

        var result = await repository.GetByReferenceIds(new List<string> { "a", "b" });

        result.Select(r => r.Id).Should().Equal(new[] { 1, 2, 3 });
    }

    [Fact]
    public async Task GetByReferenceIds_UnknownReference_ReturnsNothing()
    {
        var repository = await SeedAsync(Request(1, WalletWithdrawalRequestStatus.OnChainConfirmed));

        var result = await repository.GetByReferenceIds(new List<string> { "missing" });

        result.Should().BeEmpty();
    }

    // ---- replacement lookups --------------------------------------------------------------------------------------

    [Fact]
    public async Task GetReplacementsAsync_GroupsTheReplacementsByTheRequestTheyReplace()
    {
        var repository = await SeedAsync(
            Request(1, WalletWithdrawalRequestStatus.OnChainConfirmationPending),
            Request(2, WalletWithdrawalRequestStatus.Failed, replaces: 1),
            Request(3, WalletWithdrawalRequestStatus.OnChainConfirmationPending, replaces: 1),
            Request(4, WalletWithdrawalRequestStatus.OnChainConfirmationPending),
            Request(5, WalletWithdrawalRequestStatus.OnChainConfirmationPending, replaces: 4),
            Request(6, WalletWithdrawalRequestStatus.OnChainConfirmationPending));

        var replacements = await repository.GetReplacementsAsync(new[] { 1, 4, 6, 7 });

        replacements[1].Select(r => r.Id).Should().BeEquivalentTo(new[] { 2, 3 }, "abandoned replacements are returned too");
        replacements[4].Select(r => r.Id).Should().Equal(new[] { 5 });
        replacements[6].Should().BeEmpty("a request with no replacements is simply absent");
        replacements.Select(group => group.Key).Should().BeEquivalentTo(new[] { 1, 4 });
    }

    [Fact]
    public async Task GetRbfChainAsync_ReturnsTheWholeChainFromAnyMember()
    {
        var repository = await SeedAsync(
            Request(1, WalletWithdrawalRequestStatus.OnChainConfirmationPending),
            Request(2, WalletWithdrawalRequestStatus.OnChainConfirmationPending, replaces: 1),
            Request(3, WalletWithdrawalRequestStatus.OnChainConfirmationPending, replaces: 2),
            Request(4, WalletWithdrawalRequestStatus.Failed, replaces: 1),
            Request(5, WalletWithdrawalRequestStatus.OnChainConfirmationPending));

        var chain = await repository.GetRbfChainAsync(2);

        chain.Select(r => r.Id).Should().Equal(new[] { 1, 2, 3, 4 },
            "walking up finds what 2 replaced, walking down finds every replacement, including the abandoned sibling");
    }

    [Fact]
    public async Task GetRbfChainAsync_UnlinkedRequest_ReturnsItself()
    {
        var repository = await SeedAsync(
            Request(1, WalletWithdrawalRequestStatus.OnChainConfirmationPending),
            Request(2, WalletWithdrawalRequestStatus.OnChainConfirmationPending));

        var chain = await repository.GetRbfChainAsync(1);

        chain.Select(r => r.Id).Should().Equal(new[] { 1 });
    }

    [Fact]
    public async Task GetLiveRbfLinkedRequestIdsAsync_ReturnsTheLiveRowsWithALinkOrReplacements()
    {
        var repository = await SeedAsync(
            Request(1, WalletWithdrawalRequestStatus.OnChainConfirmationPending),
            Request(2, WalletWithdrawalRequestStatus.FinalizingPSBT, replaces: 1),
            Request(3, WalletWithdrawalRequestStatus.Pending),
            Request(4, WalletWithdrawalRequestStatus.Failed, replaces: 1),
            Request(5, WalletWithdrawalRequestStatus.OnChainConfirmed),
            Request(6, WalletWithdrawalRequestStatus.PSBTSignaturesPending, replaces: 5));

        var ids = await repository.GetLiveRbfLinkedRequestIdsAsync();

        ids.Should().BeEquivalentTo(new[] { 1, 2, 6 },
            "1 is replaced, 2 and 6 replace; 3 is unlinked, 4 and 5 are not live");
    }
}
