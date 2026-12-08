using System.Text;
using LogShip.Agent;
using LogShip.Ingest;
using LogShip.V1;

namespace LogShip.Tests;

// Same cases as tests/test_tailer.py, plus the C#-only rotation fingerprint and line-break cases.
public class TailerTests
{
    private const string L1 = "INFO  [main] 2026-11-10T19:20:00,000 A.java:1 - first\n";
    private const string L2 = "WARN  [main] 2026-11-10T19:20:01,000 B.java:2 - second\n";
    private const string Err = "ERROR [main] 2026-11-10T19:20:02,000 C.java:3 - third\n";
    private static readonly string[] Trace = ["java.io.IOException: Broken pipe\n", "\tat x.Y.z(Y.java:9)\n"];

    [Fact]
    public void HoldsLastEventUntilFileIsQuiet()
    {
        using var dir = new TempDir();
        var p = dir.File("system.log");
        File.WriteAllText(p, L1 + L2);
        var t = new FileTailer(p, "node1", new FileState());

        var b = t.Read();
        Assert.Equal(["first"], b.Events.Select(e => e.Message)); // "second" held back
        t.Commit(b);
        Assert.Equal(L1.Length, t.State.Offset);

        b = t.Read(); // file did not grow: flush
        Assert.Equal(["second"], b.Events.Select(e => e.Message));
        t.Commit(b);
        Assert.Equal((L1 + L2).Length, t.State.Offset);
    }

    [Fact]
    public void StackTraceWrittenLaterJoinsItsEvent()
    {
        using var dir = new TempDir();
        var p = dir.File("system.log");
        File.WriteAllText(p, L1 + Err);
        var t = new FileTailer(p, "n", new FileState());
        t.Commit(t.Read()); // emits L1, holds Err
        File.AppendAllText(p, string.Concat(Trace));

        var b = t.Read(); // file grew: Err still held
        Assert.Empty(b.Events);
        t.Commit(b);
        b = t.Read(); // quiet: Err comes out with its trace
        Assert.Equal("ERROR", b.Events[0].Level);
        Assert.Equal("java.io.IOException: Broken pipe", b.Events[0].Stack[0]);
    }

    [Fact]
    public void PartialLineIsNotRead()
    {
        using var dir = new TempDir();
        var p = dir.File("system.log");
        File.WriteAllText(p, L1 + L2[..20]); // writer is mid-line
        var t = new FileTailer(p, "n", new FileState());
        Assert.Equal(["first"], t.Drain().Select(e => e.Message));
        File.AppendAllText(p, L2[20..]);
        Assert.Equal(["second"], t.Drain().Select(e => e.Message));
    }

    [Fact]
    public void RestartResumesFromSavedOffset()
    {
        using var dir = new TempDir();
        var p = dir.File("system.log");
        File.WriteAllText(p, L1 + L2);
        var statePath = dir.File("state.json");
        var store = new StateStore(statePath);
        new FileTailer(p, "n", store.Get(p)).Drain();
        store.Save();

        File.AppendAllText(p, Err);
        var restarted = new StateStore(statePath); // a new agent process
        Assert.Equal(["third"], new FileTailer(p, "n", restarted.Get(p)).Drain().Select(e => e.Message));
    }

    [Fact]
    public void UncommittedBatchIsReadAgainWithSameIds()
    {
        using var dir = new TempDir();
        var p = dir.File("system.log");
        File.WriteAllText(p, L1 + L2 + Err);
        var t = new FileTailer(p, "n", new FileState());
        var first = t.Read(); // pretend the ship call failed: no commit
        var again = t.Read(); // same offset, so the same lines come back (plus the flushed last one)

        string[] Ids(TailBatch b)
        {
            var request = EventMapper.ToRequest(t, b);
            return request.Events.Select(e => DocBuilder.DocId(request, e)).ToArray();
        }

        var ids = Ids(again);
        Assert.Equal(Ids(first), ids[..first.Events.Count]);
        Assert.Equal(3, ids.Distinct().Count());
    }

    [Fact]
    public void RotationStartsNewFileFromZero()
    {
        using var dir = new TempDir();
        var p = dir.File("system.log");
        File.WriteAllText(p, L1 + L2);
        var t = new FileTailer(p, "n", new FileState());
        t.Drain();
        var oldId = t.State.FileId;

        File.Move(p, dir.File("system.log.1")); // logback rolls the file
        File.WriteAllText(p, Err); // new file, smaller than the old offset
        Assert.Equal(["third"], t.Drain().Select(e => e.Message));
        Assert.NotEqual(oldId, t.State.FileId);
    }

    [Fact]
    public void RotationToALongerFileIsCaughtByTheFingerprint()
    {
        // A size check alone misses this: the new file is already longer than the old offset.
        using var dir = new TempDir();
        var p = dir.File("system.log");
        File.WriteAllText(p, L1);
        var t = new FileTailer(p, "n", new FileState());
        t.Drain();

        File.Move(p, dir.File("system.log.1"));
        File.WriteAllText(p, L2 + Err + L1);
        Assert.Equal(["second", "third", "first"], t.Drain().Select(e => e.Message));
    }

    [Fact]
    public void KeepLevelsFilter()
    {
        using var dir = new TempDir();
        var p = dir.File("debug.log");
        File.WriteAllText(p, L1 + "DEBUG [main] 2026-11-10T19:20:00,500 D.java:4 - dbg\n" + L2);
        var t = new FileTailer(p, "n", new FileState(), new HashSet<string> { "DEBUG" });
        Assert.Equal(["dbg"], t.Drain().Select(e => e.Message));
    }

    [Fact]
    public void EventWithAStackTraceBiggerThanOneReadIsStillSent()
    {
        using var dir = new TempDir();
        var p = dir.File("system.log");
        var frame = "\tat org.apache.cassandra.Foo.bar(Foo.java:1)\n";
        var frames = string.Concat(Enumerable.Repeat(frame, (FileTailer.MaxRead / frame.Length) + 10));
        File.WriteAllText(p, Err + "java.io.IOException: big\n" + frames + L2);
        var events = new FileTailer(p, "n", new FileState()).Drain();
        Assert.Equal(["third", "second"], events.Select(e => e.Message));
        Assert.Equal("java.io.IOException: big", events[0].Stack[0]);
    }

    [Fact]
    public void SingleLineLongerThanOneReadIsCutInsteadOfStalling()
    {
        // The Python collector never gets past such a line (checked by hand: offset stays 0).
        using var dir = new TempDir();
        var p = dir.File("system.log");
        var huge = "INFO  [main] 2026-11-10T19:20:00,000 A.java:1 - " + new string('x', FileTailer.MaxRead + 10) + "\n";
        File.WriteAllText(p, huge + L2);
        var t = new FileTailer(p, "n", new FileState());
        var events = t.Drain();
        Assert.Equal(2, events.Count);
        Assert.StartsWith("xxx", events[0].Message, StringComparison.Ordinal);
        Assert.True(events[0].Message.Length < FileTailer.MaxRead);
        Assert.Equal("second", events[1].Message);
        Assert.Equal(new FileInfo(p).Length, t.State.Offset);
    }

    [Fact]
    public void OffsetsCountBytesAcrossLineBreakStylesAndUtf8()
    {
        using var dir = new TempDir();
        var p = dir.File("system.log");
        var a = "INFO  [main] 2026-11-10T19:20:00,000 A.java:1 - café\r\n";
        var b = "INFO  [main] 2026-11-10T19:20:01,000 B.java:2 - lone cr\r";
        var c = "INFO  [main] 2026-11-10T19:20:02,000 C.java:3 - 日志\n";
        File.WriteAllText(p, a + b + c, new UTF8Encoding(false));
        var events = new FileTailer(p, "n", new FileState()).Drain();
        Assert.Equal(["café", "lone cr", "日志"], events.Select(e => e.Message));
        Assert.Equal([0L, Encoding.UTF8.GetByteCount(a), Encoding.UTF8.GetByteCount(a + b)], events.Select(e => e.Offset));
    }

    [Fact]
    public void MissingFileIsNotAnError()
    {
        using var dir = new TempDir();
        var b = new FileTailer(dir.File("nope.log"), "n", new FileState()).Read();
        Assert.Empty(b.Events);
        Assert.Equal(0, b.NextOffset);
    }

    [Fact]
    public void StateStoreRoundTrips()
    {
        using var dir = new TempDir();
        var path = dir.File("state.json");
        var store = new StateStore(path);
        store.Get("a").Offset = 42;
        store.Get("a").FileId = "abc";
        store.Save();

        var loaded = new StateStore(path).Get("a");
        Assert.Equal(42, loaded.Offset);
        Assert.Equal("abc", loaded.FileId);
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void ShipRequestCarriesFileIdentityOnce()
    {
        using var dir = new TempDir();
        var p = dir.File("system.log");
        File.WriteAllText(p, L1 + L2);
        var t = new FileTailer(p, "node3", new FileState());
        var batch = t.Read();
        var request = EventMapper.ToRequest(t, batch);
        Assert.Equal("node3", request.Node);
        Assert.Equal("system.log", request.LogFile);
        Assert.Equal(batch.FileId, request.FileId);
        Assert.Equal(32, request.FileId.Length);
        Assert.Equal(Level.Info, request.Events[0].Level);
    }
}
