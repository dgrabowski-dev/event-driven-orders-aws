namespace Orders.Core.Processing;

/// <summary>Decides when to simulate a crash. Separate from the code it breaks, so tests can script it.</summary>
public interface IFaultInjector
{
    bool ShouldCrashAfterPayment();
}

public sealed class RandomFaultInjector(FaultInjectionOptions options) : IFaultInjector
{
    public bool ShouldCrashAfterPayment() =>
        options.CrashAfterPaymentRate > 0 && Random.Shared.NextDouble() < options.CrashAfterPaymentRate;
}

/// <summary>Thrown by fault injection to simulate the process dying mid-way.</summary>
public sealed class InjectedCrashException : Exception
{
    public InjectedCrashException()
        : base("Injected crash after payment, before the order was updated.")
    {
    }

    public InjectedCrashException(string message)
        : base(message)
    {
    }

    public InjectedCrashException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
