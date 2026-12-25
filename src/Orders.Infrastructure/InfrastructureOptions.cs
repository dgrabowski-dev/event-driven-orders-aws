using System.ComponentModel.DataAnnotations;

namespace Orders.Infrastructure;

/// <summary>Resource names, set as Lambda environment variables by the CDK stack.</summary>
public sealed class OrdersResourceOptions
{
    public const string Section = "Orders";

    [Required]
    public string TableName { get; set; } = "";

    [Required]
    public string PaymentsTableName { get; set; } = "";

    [Required]
    public string QueueUrl { get; set; } = "";
}
