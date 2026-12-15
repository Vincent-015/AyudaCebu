namespace Ayuda.Infrastructure;

/// <summary>crypto.randomUUID(). Replaceable only by the test hooks (deterministic ids for screenshot comparison).</summary>
public static class Ids
{
    private static Func<Guid> _next = Guid.NewGuid;

    public static string Uuid() => _next().ToString();

    internal static void UseSequence()
    {
        long counter = 0;
        _next = () => Guid.Parse($"00000000-0000-4000-8000-{Interlocked.Increment(ref counter):x12}");
    }
}
