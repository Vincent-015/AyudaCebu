using System.Diagnostics;
using Xunit;

namespace Ayuda.Tests;

/// <summary>
/// Runs the ORIGINAL Node.js test files (verbatim copies) against this port:
///  - tests/node-compat: the 46 HTTP/database tests, driving the compiled C# server through a createApp() adapter;
///  - tests/frontend:    the 17 front-end tests, against the unchanged files in wwwroot;
///  - tests/contract:    an A/B byte comparison with the original Express server (set AYUDA_ORIGINAL to its folder).
/// These need Node.js 22.13+ (node:sqlite) on PATH and are skipped when it is missing.
/// </summary>
public sealed class OriginalSuiteTests
{
    private static string Root()
    {
        if (Environment.GetEnvironmentVariable("AYUDA_ROOT") is { Length: > 0 } root) return root;
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "AyudaCebu.sln"))) directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("AyudaCebu.sln not found above the test output folder.");
    }

    private static (int ExitCode, string Output) Node(string workingDirectory, params string[] arguments)
    {
        var start = new ProcessStartInfo("node") { WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        Process process;
        try { process = Process.Start(start)!; }
        catch (System.ComponentModel.Win32Exception) { Assert.Skip("Node.js is not installed; the original JavaScript test suites were not run."); throw; }
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromMinutes(20))) { process.Kill(true); throw new TimeoutException("The Node.js suite timed out."); }
        return (process.ExitCode, stdout.Result + stderr.Result);
    }

    [Fact]
    public void OriginalBackendTestsPassAgainstTheAspNetCoreServer()
    {
        var (exitCode, output) = Node(Path.Combine(Root(), "tests", "node-compat"), "run.cjs");
        Assert.True(exitCode == 0, output);
        Assert.Contains("# fail 0", output);
    }

    [Fact]
    public void OriginalFrontEndTestsPassAgainstTheServedFiles()
    {
        var (exitCode, output) = Node(Path.Combine(Root(), "tests", "frontend"), "run.cjs");
        Assert.True(exitCode == 0, output);
        Assert.Contains("# fail 0", output);
    }

    [Fact]
    public void ResponsesMatchTheOriginalExpressServerByteForByte()
    {
        var original = Environment.GetEnvironmentVariable("AYUDA_ORIGINAL");
        if (string.IsNullOrEmpty(original) || !File.Exists(Path.Combine(original, "server", "app.cjs")))
            Assert.Skip("Set AYUDA_ORIGINAL to the original AYUDA 2.0 folder (with node_modules installed) to run the A/B contract comparison.");
        var (exitCode, output) = Node(Path.Combine(Root(), "tests", "contract"), "contract.cjs", original!);
        Assert.True(exitCode == 0, output);
        Assert.Contains(" 0 different.", output);
    }
}
