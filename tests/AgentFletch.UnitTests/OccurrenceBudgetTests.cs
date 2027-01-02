using AgentFletch.Scheduling;

namespace AgentFletch.UnitTests;

public class OccurrenceBudgetTests
{
    [Fact]
    public void CountsEveryAdmissionAtFullReserveIncludingLowerEstimates()
    {
        var budget = new OccurrenceBudget(3, 1024, 256, 900, 1800);
        Assert.Equal(new OccurrenceBudget.Reservation(1, 1024, 256, 900), budget.Quote(0, 1));
        Assert.Equal(new OccurrenceBudget.Reservation(2, 2048, 512, 1800), budget.Quote(1, 900));
        Assert.Null(budget.Quote(2, 1));
        Assert.Null((budget with { TotalMicroUsd = 1799 }).Quote(1, 1));
        Assert.Null(budget.Quote(0, 901));
    }

    [Fact]
    public void UnknownPriceIsNeverFreeAndEvenFreeRunsAreFinite()
    {
        var free = new OccurrenceBudget(1, 32, 8, 0, 0);
        Assert.Null(free.Quote(0, null));
        Assert.Null(free.Quote(0, -1));
        Assert.Null(free.Quote(-1, 0));
        Assert.Null((free with { OutputTokens = 0 }).Quote(0, 0));
        Assert.NotNull(free.Quote(0, 0));
        Assert.Null(free.Quote(1, 0));
    }

    [Fact]
    public void LargeCountsCannotWrapIntoAvailableCapacity()
    {
        var budget = new OccurrenceBudget(int.MaxValue, int.MaxValue, 32, long.MaxValue, long.MaxValue);
        Assert.Null(budget.Quote(1, 1));
        Assert.Null(budget.Quote(int.MaxValue, 1));
        var last = (budget with { ReserveMicroUsd = 1 }).Quote(int.MaxValue - 1, 1);
        Assert.Equal((long)int.MaxValue * int.MaxValue, last!.InputTokens);
    }
}
