using System.Runtime.CompilerServices;
using OpenScan.Contracts;
using OpenScan.Core;
using OpenScan.Persistence;

namespace OpenScan.Tests;

/// <summary>Arrêt d'une numérisation en cours : pages conservées, scanner libéré, état "Cancelled".</summary>
public class JobStopTests : IDisposable
{
    public enum OnStop { Throws, EndsSilently, FailsDifferently }

    private readonly string _storageDirectory =
        Path.Combine(Path.GetTempPath(), "openscan-tests-" + Guid.NewGuid().ToString("n"));

    public void Dispose()
    {
        if (Directory.Exists(_storageDirectory))
        {
            Directory.Delete(_storageDirectory, recursive: true);
        }
    }

    [Theory]
    [InlineData(OnStop.Throws)]
    [InlineData(OnStop.EndsSilently)]
    [InlineData(OnStop.FailsDifferently)]
    public async Task CancelJobAsync_KeepsScannedPagesAndFreesScanner(OnStop behaviour)
    {
        var backend = new FeedingBackend(pages: 6, behaviour);
        var devices = new DeviceManager([backend]);
        await devices.DiscoverAllAsync();
        var jobRepository = new JobManagerTests.InMemoryJobRepository();
        var pageRepository = new JobManagerTests.InMemoryPageRepository();
        var events = new InMemoryEventBus();
        var jobs = new JobManager(devices, events, jobRepository, pageRepository,
            new FileSystemPageStorage(_storageDirectory));

        // Une reprise lancée dès la réception de l'événement doit trouver le scanner libre
        var resumed = new TaskCompletionSource<ScanJob>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeStarted = false;
        events.Subscribe(async evt =>
        {
            if (evt.Event != EventNames.ScanCancelled || resumeStarted) return;
            resumeStarted = true;
            try { resumed.SetResult(await jobs.ResumeJobAsync(evt.JobId!)); }
            catch (Exception ex) { resumed.SetException(ex); }
        });

        var scannerId = devices.GetKnownScanners()[0].Id;
        var job = await jobs.StartScanAsync(scannerId, new ScanProfile { Id = "p1", Source = "adf" });
        await backend.AllPagesFed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await jobs.CancelJobAsync(job.Id);

        var resumedJob = await resumed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(JobStatus.Running, resumedJob.Status);
        var pages = await pageRepository.ListByJobAsync(job.Id);
        Assert.True(pages.Count() >= 6, $"{pages.Count()} pages conservées sur 6");
        await jobs.CancelJobAsync(job.Id);
    }

    /// <summary>Fournit toutes ses pages d'un coup puis attend l'arrêt, comme un chargeur encore en marche.</summary>
    private sealed class FeedingBackend(int pages, OnStop behaviour) : IScannerBackend
    {
        public TaskCompletionSource AllPagesFed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string BackendId => "feeding";

        public Task<IReadOnlyList<Scanner>> DiscoverAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<Scanner>>([new Scanner { Id = "feeding-1", Name = "Chargeur", Backend = "feeding" }]);
        public Task OpenAsync(string scannerId, CancellationToken ct = default) => Task.CompletedTask;
        public Task CloseAsync(string scannerId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<ScannerCapabilities> GetCapabilitiesAsync(string scannerId, CancellationToken ct = default) =>
            Task.FromResult(new ScannerCapabilities { Sources = ["adf"], Resolutions = [300], PixelFormats = ["color"] });
        public Task ConfigureAsync(string scannerId, string jobId, EffectiveConfiguration configuration, CancellationToken ct = default) => Task.CompletedTask;
        public Task StartAsync(string scannerId, string jobId, CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAsync(string scannerId, string jobId, CancellationToken ct = default) => Task.CompletedTask;
        public Task<ScannerStatus> GetStatusAsync(string scannerId, CancellationToken ct = default) => Task.FromResult(ScannerStatus.Idle);
        public Task CancelAsync(string scannerId, string jobId, CancellationToken ct = default) => Task.CompletedTask;

        public async IAsyncEnumerable<AcquiredPage> AcquireAsync(
            string scannerId, string jobId, [EnumeratorCancellation] CancellationToken ct = default)
        {
            for (var i = 1; i <= pages; i++)
            {
                yield return new AcquiredPage { PageNumber = i, Width = 10, Height = 10, Dpi = 300, Data = new MemoryStream([1, 2, 3]) };
            }

            AllPagesFed.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException) when (behaviour == OnStop.EndsSilently)
            {
            }
            catch (OperationCanceledException) when (behaviour == OnStop.FailsDifferently)
            {
                throw new ScanEngineException(ErrorCode.DriverError, "pilote interrompu", recoverable: false);
            }
        }
    }
}
