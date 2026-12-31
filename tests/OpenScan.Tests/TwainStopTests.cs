using OpenScan.Backends.Twain;
using OpenScan.Contracts;

namespace OpenScan.Tests;

/// <summary>Arrêt d'un scan TWAIN : le worker termine proprement et les pages déjà numérisées arrivent.</summary>
public class TwainStopTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "openscan-twain-stop-" + Guid.NewGuid().ToString("n"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public async Task Cancel_LetsWorkerDeliverScannedPagesBeforeStopping()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // le worker simulé est un script shell
        }

        Directory.CreateDirectory(_directory);
        var jobId = "JOB-STOP-" + Guid.NewGuid().ToString("n");
        foreach (var n in new[] { 1, 2 })
        {
            await File.WriteAllBytesAsync(Path.Combine(_directory, $"p{n}.bmp"), [1]);
        }

        // Page 1, puis attente de la demande d'arrêt, puis la page restée en mémoire et la fin du lot
        var script = Path.Combine(_directory, "worker.sh");
        string Page(int n) =>
            $"echo '{WorkerProtocol.SerializeResponse(new PageAcquiredResponse(jobId, n, $"{_directory}/p{n}.bmp", 1, 1, 300, "color", "adf"))}'";
        await File.WriteAllTextAsync(script, string.Join('\n',
            "#!/bin/sh",
            "read configure; read acquire",
            Page(1),
            $"while [ ! -f '{WorkerProtocol.StopFlagPath(jobId)}' ]; do sleep 0.05; done",
            "sleep 0.3",
            Page(2),
            $"""echo '{WorkerProtocol.SerializeResponse(new BatchCompleteResponse(jobId))}'""",
            "read exit") + "\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var backend = new TwainScannerBackend(customWorkerExecutablePath: script);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await backend.ConfigureAsync("twain:test", jobId, new EffectiveConfiguration { Effective = new Dictionary<string, object?>() });

        var received = new List<int>();
        await foreach (var acquired in backend.AcquireAsync("twain:test", jobId, cts.Token))
        {
            received.Add(acquired.PageNumber);
            await acquired.Data.DisposeAsync();
            if (acquired.PageNumber == 1)
            {
                cts.Cancel();
                await backend.CancelAsync("twain:test", jobId);
            }
        }

        Assert.Equal([1, 2], received);
    }
}
