using Emulator.Core;
using Emulator.Core.Data;
using Emulator.Core.Roblox;
using Xunit;

namespace Emulator.Tests;

/// <summary>
/// The file-backed store: the script library, run history and settings.
/// </summary>
/// <remarks>
/// This had no tests while it was SQLite, which is part of why replacing it was worth
/// doing carefully. Each test gets its own directory, so none of them can touch the real
/// one under <c>%LOCALAPPDATA%</c>.
/// </remarks>
public sealed class StoreTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "EmulatorStoreTests",
        Guid.NewGuid().ToString("N"));

    private EmulatorStore NewStore() => new(_root);

    // ------------------------------------------------------------- library

    /// <summary>
    /// A saved script is a real <c>.luau</c> file on disk, which is the point of the
    /// library being a directory rather than a table.
    /// </summary>
    [Fact]
    public void ASavedScriptIsAFileOnDisk()
    {
        using EmulatorStore store = NewStore();
        store.SaveToLibrary("hello", "print('hi')");

        string expected = Path.Combine(_root, "library", "hello.luau");

        Assert.True(File.Exists(expected));
        Assert.Equal("print('hi')", File.ReadAllText(expected));
    }

    [Fact]
    public void TheLibraryRoundTripsAndSortsByName()
    {
        using EmulatorStore store = NewStore();
        store.SaveToLibrary("zebra", "z");
        store.SaveToLibrary("apple", "a");

        Assert.Equal(["apple", "zebra"], store.GetLibrary().Select(script => script.Name));
        Assert.Equal("a", store.GetLibrary()[0].Source);
    }

    /// <summary>Saving the same name twice replaces it rather than adding a second.</summary>
    [Fact]
    public void SavingAnExistingNameReplacesIt()
    {
        using EmulatorStore store = NewStore();
        store.SaveToLibrary("script", "first");
        store.SaveToLibrary("script", "second");

        LibraryScript only = Assert.Single(store.GetLibrary());
        Assert.Equal("second", only.Source);
    }

    [Fact]
    public void DeletingRemovesTheScript()
    {
        using EmulatorStore store = NewStore();
        store.SaveToLibrary("doomed", "x");
        store.DeleteFromLibrary("doomed");

        Assert.Empty(store.GetLibrary());
    }

    /// <summary>
    /// A script dropped into the library directory by hand is picked up, because reads go
    /// to disk rather than to a cache.
    /// </summary>
    [Fact]
    public void AFileDroppedInByHandIsFound()
    {
        using EmulatorStore store = NewStore();
        File.WriteAllText(Path.Combine(_root, "library", "dropped.luau"), "print(1)");

        LibraryScript found = Assert.Single(store.GetLibrary());

        Assert.Equal("dropped", found.Name);
        Assert.Equal("print(1)", found.Source);
    }

    /// <summary>
    /// The name comes from a prompt the user typed into, so a name that would escape the
    /// library directory is refused rather than quietly rewritten.
    /// </summary>
    [Theory]
    [InlineData("../escape")]
    [InlineData("sub/script")]
    [InlineData("sub\\script")]
    [InlineData("")]
    public void ANameThatWouldLeaveTheLibraryIsRefused(string name)
    {
        using EmulatorStore store = NewStore();

        Assert.Throws<ArgumentException>(() => store.SaveToLibrary(name, "x"));
        Assert.Empty(store.GetLibrary());
    }

    // --------------------------------------------------------- run history

    /// <summary>Runs come back newest first, which is the order the history pane shows.</summary>
    [Fact]
    public void RunsAreReturnedNewestFirst()
    {
        using EmulatorStore store = NewStore();
        store.RecordRun("Script", "a", "Completed", null, 0.1);
        store.RecordRun("Script", "b", "RuntimeError", "boom", 0.2);

        IReadOnlyList<RunRecord> runs = store.GetRuns();

        Assert.Equal(2, runs.Count);
        Assert.Equal("b", runs[0].Source);
        Assert.Equal("boom", runs[0].Error);
        Assert.Equal("a", runs[1].Source);
    }

    [Fact]
    public void TheRunLimitIsRespectedAndClearingEmptiesIt()
    {
        using EmulatorStore store = NewStore();

        for (var i = 0; i < 5; i++)
            store.RecordRun("Script", i.ToString(), "Completed", null, 0);

        Assert.Equal(2, store.GetRuns(2).Count);
        Assert.Equal("4", store.GetRuns(2)[0].Source);

        store.ClearRuns();
        Assert.Empty(store.GetRuns());
    }

    // ------------------------------------------------------------ settings

    [Fact]
    public void SettingsRoundTripAndUnsetKeysAreNull()
    {
        using EmulatorStore store = NewStore();

        Assert.Null(store.GetSetting("nothing"));

        store.SetSetting("executorName", "TestExecutor");
        Assert.Equal("TestExecutor", store.GetSetting("executorName"));

        store.SetSetting("executorName", "Something Else");
        Assert.Equal("Something Else", store.GetSetting("executorName"));
    }

    /// <summary>
    /// The whole settings object survives a restart, which is what the UI actually relies
    /// on - a second store over the same directory is the restart.
    /// </summary>
    [Fact]
    public void SettingsSurviveAcrossStoreInstances()
    {
        var settings = new EmulatorSettings
        {
            AllowHttp = true,
            AllowLoadstring = true,
            PlaySounds = false,
            ExecutorName = "TestExecutor",
            ExecutorVersion = "7.8.9",
            ScriptTimeout = TimeSpan.FromSeconds(45),
        };

        var identity = new GameIdentity
        {
            PlaceId = 1234567890,
            PlaceName = "A Place",
            CreatorId = 943135088,
            CreatorName = "A Studio",
            CreatorType = "Group",
        };

        using (EmulatorStore writer = NewStore())
            writer.SaveSettings(settings, identity);

        var restored = new EmulatorSettings();
        var restoredIdentity = new GameIdentity();

        using (EmulatorStore reader = NewStore())
            reader.LoadSettings(restored, restoredIdentity);

        Assert.True(restored.AllowHttp);
        Assert.True(restored.AllowLoadstring);
        Assert.False(restored.PlaySounds);
        Assert.Equal("TestExecutor", restored.ExecutorName);
        Assert.Equal("7.8.9", restored.ExecutorVersion);
        Assert.Equal(TimeSpan.FromSeconds(45), restored.ScriptTimeout);
        Assert.Equal(1234567890, restoredIdentity.PlaceId);
        Assert.Equal("A Place", restoredIdentity.PlaceName);
        Assert.Equal(943135088, restoredIdentity.CreatorId);
        Assert.Equal("A Studio", restoredIdentity.CreatorName);
        Assert.Equal("Group", restoredIdentity.CreatorType);
    }

    /// <summary>A launch that changes no setting must not come back as another machine.</summary>
    [Fact]
    public void TheHardwareIdIsKeptFromTheFirstLaunch()
    {
        var first = new EmulatorSettings();
        var second = new EmulatorSettings();
        Assert.NotEqual(first.Hwid, second.Hwid);

        using EmulatorStore store = NewStore();
        store.LoadSettings(first, new GameIdentity());
        store.LoadSettings(second, new GameIdentity());

        Assert.Equal(first.Hwid, second.Hwid);
    }

    [Fact]
    public void TheEmulatorsOwnVersionIsNotSaved()
    {
        using EmulatorStore store = NewStore();

        store.SaveSettings(new EmulatorSettings { ExecutorVersion = "7.8.9" }, new GameIdentity());
        store.SaveSettings(new EmulatorSettings(), new GameIdentity());

        Assert.Equal("", store.GetSetting("executorVersion"));
    }

    /// <summary>
    /// A half-written settings file would otherwise be parsed on the next launch, so writes
    /// land through a temporary file and leave nothing behind.
    /// </summary>
    [Fact]
    public void WritesLeaveNoTemporaryFiles()
    {
        using EmulatorStore store = NewStore();
        store.SetSetting("key", "value");
        store.RecordRun("Script", "x", "Completed", null, 0);

        Assert.Empty(Directory.EnumerateFiles(_root, "*.tmp", SearchOption.AllDirectories));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
