using SenseBridge.Recovery;

namespace SenseBridge.Tests;

public sealed class SystemJournalTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "sb-journal-" + Guid.NewGuid().ToString("N"), "journal.json");

    public void Dispose()
    {
        var dir = Path.GetDirectoryName(_path)!;
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    private sealed class FakeHandler(string kind, bool succeed) : IRollbackHandler
    {
        public List<string> Reverted { get; } = [];
        public string Kind { get; } = kind;

        public bool Revert(JournalEntry entry)
        {
            Reverted.Add(entry.Data);
            return succeed;
        }
    }

    [Fact]
    public void CompletedEntriesAreNotReverted()
    {
        var j = new SystemJournal(_path);
        var h = new FakeHandler("hide", succeed: true);
        j.RegisterHandler(h);
        var id = j.Record("hide", "a");
        j.Complete(id);
        Assert.Equal((0, 0), j.RevertAll("test"));
        Assert.Empty(h.Reverted);
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public void LeftoversAreRevertedNewestFirstAcrossInstances()
    {
        var first = new SystemJournal(_path);
        first.Record("hide", "a");
        first.Record("hide", "b");

        // "Next start after a crash": a fresh instance sees the file.
        var second = new SystemJournal(_path);
        var h = new FakeHandler("hide", succeed: true);
        second.RegisterHandler(h);
        Assert.Equal((2, 0), second.RevertAll("crash recovery"));
        Assert.Equal(["b", "a"], h.Reverted);
        Assert.Empty(second.Entries);
    }

    [Fact]
    public void PanicRestoreCountsWhatStoppingUndidToo()
    {
        var j = new SystemJournal(_path);
        j.RegisterHandler(new FakeHandler("hide", succeed: true));
        var emulation = j.Record("hide", "undone by stopping the emulation");
        j.Record("hide", "undone from the journal");
        j.Record("unknown-kind", "stays");
        Assert.Equal((2, 1), j.StopAndRevertAll(() => j.Complete(emulation), "test"));
        Assert.Equal((0, 1), j.StopAndRevertAll(() => { }, "again"));
    }

    [Fact]
    public void FailedOrUnknownEntriesStayForNextAttempt()
    {
        var j = new SystemJournal(_path);
        j.RegisterHandler(new FakeHandler("hide", succeed: false));
        j.Record("hide", "a");
        j.Record("unknown-kind", "b");
        Assert.Equal((0, 2), j.RevertAll("test"));
        Assert.Equal(2, j.Entries.Count);
    }

    [Fact]
    public void CorruptJournalWithoutBackupDoesNotThrowAndKeepsACopy()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(_path, "{{{");
        var j = new SystemJournal(_path);
        Assert.Empty(j.Entries);
        Assert.True(j.Damaged);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(_path)!, "journal.json.corrupt-*"));
    }
}
