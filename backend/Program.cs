using ChestCounter;

var (replayDirArg, dataDirArg, port, once, help) = BackendHost.ParseArgs(args);

if (help)
{
    Console.WriteLine("""
        ChestTracker Backend

        Options:
          --replay-dir <dir>   Fortnite .replay directory (overrides FORTNITE_REPLAY_DIR and config.json)
          --demos <dir>        Alias for --replay-dir
          --data <dir>         Config/data directory
          --port <port>        Local 127.0.0.1 HTTP/SSE port (default: 17432, or CHESTTRACKER_PORT)
          --once               Scan finished replays once and exit
        """);
    return 0;
}

if (once)
{
    var dataDir = string.IsNullOrWhiteSpace(dataDirArg) ? Store.DefaultFolder() : ReplayDirectoryResolver.ExpandPath(dataDirArg);
    using var tracker = new TrackerService(dataDir, replayDirArg, new SseHub());
    var added = tracker.RunOnce();
    Console.WriteLine($"Scan complete. New matches parsed: {added}");
    return 0;
}

await using var instance = BackendHost.Build(replayDirArg, dataDirArg, port);
instance.Tracker.Start();
Console.WriteLine($"ChestTracker backend listening on {instance.BaseUrl}");
Console.WriteLine($"Replay directory ({instance.Tracker.ReplayDir.Source}): {instance.Tracker.ReplayDir.Path}");

await instance.App.RunAsync();
return 0;
