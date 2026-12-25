namespace Orders.Core.Processing;

public enum ProcessingOutcome
{
    Confirmed,
    Declined,

    /// <summary>Already processed. Acknowledge the message and do nothing.</summary>
    Duplicate,

    /// <summary>Another processor is working on it. Leave the message on the queue to retry.</summary>
    RetryLater,

    /// <summary>The order id was reused with different contents. Acknowledge, and alert.</summary>
    Conflict,

    /// <summary>Our lease expired and another processor finished the order. Acknowledge.</summary>
    LostLease,
}

public static class ProcessingOutcomeExtensions
{
    /// <summary>Whether the SQS message can be deleted.</summary>
    public static bool ShouldAcknowledge(this ProcessingOutcome outcome) => outcome != ProcessingOutcome.RetryLater;
}
