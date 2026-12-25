namespace Orders.Core.Orders;

/// <summary>Stored as text in DynamoDB. The names are part of the data contract.</summary>
public enum OrderStatus
{
    /// <summary>A processor holds the lease and is taking payment.</summary>
    Processing,

    /// <summary>Payment was approved. Final.</summary>
    Confirmed,

    /// <summary>Payment was declined. Final.</summary>
    Declined,
}
