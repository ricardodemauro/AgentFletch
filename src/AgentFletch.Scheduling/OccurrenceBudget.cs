namespace AgentFletch.Scheduling;

/// <summary>
/// Arithmetic for an immutable, tool-free schedule budget with one request per admission.
/// The ledger supplies the count of all prior reservations, including cancellations.
/// A quote grants no authority and must never be used as a settlement or a lock.
/// </summary>
public sealed record OccurrenceBudget(int MaxOccurrences, int InputTokens, int OutputTokens,
    long ReserveMicroUsd, long TotalMicroUsd)
{
    // Charge the full fixed reserve against capacity. Never recycle a cheaper result.
    public Reservation? Quote(int reserved, long? estimatedMicroUsd)
    {
        if (reserved < 0 || reserved >= MaxOccurrences || InputTokens <= 0 || OutputTokens <= 0 ||
            estimatedMicroUsd is null or < 0 || estimatedMicroUsd > ReserveMicroUsd ||
            TotalMicroUsd < 0 || ReserveMicroUsd > TotalMicroUsd / (reserved + 1))
            return null;

        var count = reserved + 1;
        return new(count, (long)count * InputTokens, (long)count * OutputTokens, count * ReserveMicroUsd);
    }

    /// <summary>Cumulative ceilings after admission, never observed usage or actual debit.</summary>
    public sealed record Reservation(int Requests, long InputTokens, long OutputTokens, long ReservedMicroUsd);
}
