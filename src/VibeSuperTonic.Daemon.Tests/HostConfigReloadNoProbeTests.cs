using VibeSuperTonic.Daemon;
using Xunit;

namespace VibeSuperTonic.Daemon.Tests;

[Collection(ProcessEnvironmentCollection.Name)]
public sealed class HostConfigReloadNoProbeTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"vst-noprobe-{Guid.NewGuid():N}");

    private string Data => Path.Combine(_root, "data");
    private string Models => Path.Combine(_root, "models");

    public HostConfigReloadNoProbeTests()
    {
        Directory.CreateDirectory(Data);
        Directory.CreateDirectory(Path.Combine(Models, "onnx"));
    }

    public void Dispose()
    {
        MachineFacts.OsPowerStateReaderForTest = null;
        MachineFacts.ClearPowerStateCacheForTest();
        LinuxDataPaths.InvalidateWritableCacheForTest();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task TryEnsureWritable_probes_once_and_repeated_HostConfig_Reload_creates_zero_probe_files()
    {
        LinuxDataPaths.InvalidateWritableCacheForTest();

        int probesCreated = 0;
        using var firstProbeSeen = new ManualResetEventSlim(false);
        using var watcher = new FileSystemWatcher(Data, ".write-probe-*")
        {
            NotifyFilter = NotifyFilters.FileName,
            EnableRaisingEvents = true,
        };
        watcher.Created += (_, _) =>
        {
            Interlocked.Increment(ref probesCreated);
            firstProbeSeen.Set();
        };

        var config = new HostConfig(Data, Models);
        Assert.True(config.Reload(force: true));
        Assert.True(firstProbeSeen.Wait(TimeSpan.FromSeconds(2)), "Expected initial TryEnsureWritable probe event");
        Assert.Equal(1, Volatile.Read(ref probesCreated));
        Assert.Empty(Directory.GetFiles(Data, ".write-probe-*"));

        // Repeated HostConfig.Reload calls (including settings edits & force: true) must NOT probe again.
        for (int i = 0; i < 10; i++)
        {
            File.WriteAllText(Path.Combine(Data, "settings.json"), $$"""{ "TotalStep": {{4 + (i % 5)}} }""");
            Assert.True(config.Reload(force: true));
            Assert.Empty(Directory.GetFiles(Data, ".write-probe-*"));
            Assert.DoesNotContain(config.Notes, n => n.Contains("not writable", StringComparison.OrdinalIgnoreCase));
        }

        // Allow any asynchronous inotify callbacks to flush before asserting count stayed 1.
        await Task.Delay(50);
        Assert.Equal(1, Volatile.Read(ref probesCreated));

        // Explicit force: true on TryEnsureWritable re-probes when requested.
        Assert.True(LinuxDataPaths.TryEnsureWritable(Data, force: true));
        Assert.Empty(Directory.GetFiles(Data, ".write-probe-*"));
    }

    [Fact]
    public void TryEnsureWritable_reprobes_only_when_directory_is_missing_after_invalidation()
    {
        string subData = Path.Combine(_root, "sub-data");
        LinuxDataPaths.InvalidateWritableCacheForTest();

        Assert.True(LinuxDataPaths.TryEnsureWritable(subData));
        Assert.True(Directory.Exists(subData));
        Assert.Empty(Directory.GetFiles(subData, ".write-probe-*"));

        // Remove directory -> TryEnsureWritable notices Directory.Exists == false and recreates it.
        Directory.Delete(subData, recursive: true);
        Assert.False(Directory.Exists(subData));
        Assert.True(LinuxDataPaths.TryEnsureWritable(subData));
        Assert.True(Directory.Exists(subData));
        Assert.Empty(Directory.GetFiles(subData, ".write-probe-*"));
    }

    [Fact]
    public void MachineFacts_PowerState_caches_OS_reads_for_3s_and_VST_POWER_overrides_immediately()
    {
        string? prevPower = Environment.GetEnvironmentVariable("VST_POWER");
        try
        {
            Environment.SetEnvironmentVariable("VST_POWER", null);
            MachineFacts.ClearPowerStateCacheForTest();

            int osReads = 0;
            string nextState = "battery";
            MachineFacts.OsPowerStateReaderForTest = () =>
            {
                Interlocked.Increment(ref osReads);
                return nextState;
            };

            // First read invokes OS reader once and caches for 3s.
            Assert.Equal("battery", MachineFacts.PowerState());
            Assert.Equal(1, osReads);

            // Change underlying OS state within 3s window; cached value holds and reader is not re-invoked.
            nextState = "ac";
            Assert.Equal("battery", MachineFacts.PowerState());
            Assert.Equal("battery", MachineFacts.PowerState());
            Assert.Equal(1, osReads);

            // VST_POWER override takes precedence immediately without waiting for cache expiry or touching reader.
            Environment.SetEnvironmentVariable("VST_POWER", "ac");
            Assert.Equal("ac", MachineFacts.PowerState());
            Assert.Equal(1, osReads);

            Environment.SetEnvironmentVariable("VST_POWER", "BATTERY");
            Assert.Equal("battery", MachineFacts.PowerState());
            Assert.Equal(1, osReads);

            // Clearing VST_POWER falls back to the still-valid cache until ClearPowerStateCacheForTest().
            Environment.SetEnvironmentVariable("VST_POWER", null);
            Assert.Equal("battery", MachineFacts.PowerState());
            Assert.Equal(1, osReads);

            MachineFacts.ClearPowerStateCacheForTest();
            Assert.Equal("ac", MachineFacts.PowerState());
            Assert.Equal(2, osReads);
        }
        finally
        {
            MachineFacts.OsPowerStateReaderForTest = null;
            MachineFacts.ClearPowerStateCacheForTest();
            Environment.SetEnvironmentVariable("VST_POWER", prevPower);
        }
    }
}
