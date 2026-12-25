namespace Orders.Core.Messaging;

public interface IOrderPublisher
{
    Task PublishAsync(OrderPlacedMessage message, CancellationToken cancellationToken);
}
