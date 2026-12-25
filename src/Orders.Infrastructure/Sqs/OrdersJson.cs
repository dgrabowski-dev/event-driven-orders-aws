using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orders.Infrastructure.Sqs;

public static class OrdersJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };
}
