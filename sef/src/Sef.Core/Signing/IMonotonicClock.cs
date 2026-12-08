namespace Sef.Core.Signing;

public interface IMonotonicClock
{
    long ElapsedMilliseconds { get; }
}

public sealed class TickCountClock : IMonotonicClock
{
    public long ElapsedMilliseconds => Environment.TickCount64;
}
