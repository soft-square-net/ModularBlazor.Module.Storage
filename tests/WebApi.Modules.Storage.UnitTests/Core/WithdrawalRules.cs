using soft.square.net.WebApi.Modules.Storage.Core.EventAggregate;
using static soft.square.net.WebApi.Modules.Storage.UnitTests.Tree;

namespace soft.square.net.WebApi.Modules.Storage.UnitTests.Core;

/// <summary>What a withdrawal covers, and when a new version starts clean (MD3a).</summary>
public class WithdrawalRules
{
    private static Item TwoVersions()
    {
        var file = File(Root(), "lead.jpg");
        file.AddVersion(FileVersion.Create($"t/acme/2026/12/{Guid.NewGuid():N}", 5, "image/jpeg", "ana", Now), "ana", Now);
        return file;
    }

    private static void Upload(Item file) =>
        file.AddVersion(FileVersion.Create($"t/acme/2026/12/{Guid.NewGuid():N}", 5, "image/jpeg", "ana", Now), "ana", Now);

    [Theory]
    [InlineData(WithdrawalReason.Legal)]
    [InlineData(WithdrawalReason.Rights)]
    public void ALegalOrRightsWithdrawalCoversEveryVersionAndTheNextOnes(WithdrawalReason reason)
    {
        var file = TwoVersions();
        file.Withdraw(null, reason, null, "ana", Now);
        Upload(file);

        file.IsWithdrawn(1).ShouldBeTrue();
        file.IsWithdrawn(2).ShouldBeTrue();
        file.IsWithdrawn(3).ShouldBeTrue();
        file.CurrentWithdrawal!.Reason.ShouldBe(reason);
    }

    [Fact]
    public void ANewVersionStartsCleanOnlyAfterAWholeFileEditorialWithdrawal()
    {
        var file = TwoVersions();
        file.Withdraw(null, WithdrawalReason.Editorial, "wrong crop", "ana", Now);
        Upload(file);

        file.IsWithdrawn(2).ShouldBeTrue();
        file.IsWithdrawn(3).ShouldBeFalse();
        file.CurrentWithdrawal.ShouldBeNull();
    }

    [Fact]
    public void AVersionWithdrawalCoversThatVersionOnly()
    {
        var file = TwoVersions();
        file.Withdraw(1, WithdrawalReason.Rights, null, "ana", Now);

        file.IsWithdrawn(1).ShouldBeTrue();
        file.IsWithdrawn(2).ShouldBeFalse();
        Should.Throw<DomainException>(() => file.RestoreVersion(1, "ana", Now));
    }

    [Fact]
    public void TheSameScopeCannotBeWithdrawnTwiceAndReinstatingEndsIt()
    {
        var file = TwoVersions();
        file.Withdraw(null, WithdrawalReason.Legal, null, "ana", Now);

        Should.Throw<DomainException>(() => file.Withdraw(null, WithdrawalReason.Rights, null, "ana", Now));
        Should.Throw<DomainException>(() => file.Withdraw(2, WithdrawalReason.Rights, null, "ana", Now));
        Should.Throw<DomainException>(() => file.Reinstate(2, "ana", Now)); // withdrawn with the whole file

        var ended = file.Reinstate(null, "lee", Now);
        ended.ReinstatedBy.ShouldBe("lee");
        file.IsWithdrawn(2).ShouldBeFalse();
        file.Withdrawals.Count.ShouldBe(1); // kept as history
        Should.Throw<DomainException>(() => file.Reinstate(null, "lee", Now));
    }

    [Fact]
    public void WithdrawingRaisesFeedEventsWithTheReasonButNotTheNote()
    {
        var file = TwoVersions();
        ((IHasDomainEvents)file).TakeDomainEvents();
        file.Withdraw(2, WithdrawalReason.Legal, "court order 12/2026", "ana", Now);
        file.Reinstate(2, "ana", Now);

        var events = ((IHasDomainEvents)file).TakeDomainEvents().OfType<ItemEvent>().ToList();
        events.Select(e => (e.Type, e.FileVersion, e.Detail)).ShouldBe([
            (StorageEventTypes.Withdrawn, (int?)2, "legal"),
            (StorageEventTypes.Reinstated, (int?)2, "legal")]);
    }

    [Fact]
    public void AFolderAndAMissingVersionCannotBeWithdrawn()
    {
        var root = Root();
        Should.Throw<DomainException>(() => Folder(root, "x").Withdraw(null, WithdrawalReason.Legal, null, "ana", Now));
        Should.Throw<DomainException>(() => File(root, "a.txt").Withdraw(7, WithdrawalReason.Legal, null, "ana", Now));
        Should.Throw<DomainException>(() => File(root, "b.txt").Withdraw(null, WithdrawalReason.Legal, new string('x', 1001), "ana", Now));
    }
}
