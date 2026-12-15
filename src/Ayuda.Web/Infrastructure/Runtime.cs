namespace Ayuda.Infrastructure;

/// <summary>Milliseconds since the Unix epoch, like Date.now(). Replaceable for tests.</summary>
public interface IClock
{
    long Now();
}

public sealed class SystemClock : IClock
{
    public long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

/// <summary>
/// The original server ran on Node's single-threaded event loop: everything between two
/// <c>await</c>s ran without interruption, which is what made its read-check-write sequences
/// safe. ASP.NET Core runs requests in parallel, so every handler holds this gate and gives it
/// up only where the Node code awaited (password hashing, e-mail delivery, reverse geocoding).
/// </summary>
public sealed class EventLoop
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<IDisposable> EnterAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        return new Releaser(_gate);
    }

    /// <summary>Runs <paramref name="work"/> with the gate released, then takes it back (a Node <c>await</c>).</summary>
    public async Task<T> Yield<T>(Func<Task<T>> work)
    {
        _gate.Release();
        try { return await work().ConfigureAwait(false); }
        finally { await _gate.WaitAsync().ConfigureAwait(false); }
    }

    public async Task Yield(Func<Task> work)
    {
        _gate.Release();
        try { await work().ConfigureAwait(false); }
        finally { await _gate.WaitAsync().ConfigureAwait(false); }
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) gate.Release();
        }
    }
}

/// <summary>Writes the server's console messages exactly as the Node server did (console.log / console.warn / console.error).</summary>
public interface IAppLogger
{
    void Error(string message);
}

public sealed class ConsoleAppLogger : IAppLogger
{
    public void Error(string message) => Console.Error.WriteLine(message);
}
