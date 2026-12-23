using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Shiny.Locations.Infrastructure;


/// <summary>
/// The answered-query log, as JSON lines in one folder (the app group container on iOS, app files on Android).
/// <list type="bullet">
/// <item><c>queue.jsonl</c> - records not yet raised through OnReplied. The iOS extension appends here.</item>
/// <item><c>recent.jsonl</c> - the last N records, oldest first, behind GetRecentQueries.</item>
/// </list>
/// The app drains the queue by renaming it first, so a record the extension appends meanwhile starts a new queue
/// rather than being lost; a torn line (a write cut short) is skipped.
/// </summary>
sealed class LocationQueryStore(string directory, int recentLimit)
{
    const string QueueFile = "queue.jsonl";
    const string DrainingPattern = "queue.*.draining";
    const string RecentFile = "recent.jsonl";

    readonly object sync = new();

    public string Directory => directory;
    string QueuePath => Path.Combine(directory, QueueFile);
    string RecentPath => Path.Combine(directory, RecentFile);


    public void Enqueue(LocationQueryRecord record, LocationPushPlatform platform)
    {
        lock (this.sync)
        {
            System.IO.Directory.CreateDirectory(directory);
            File.AppendAllText(this.QueuePath, LocationReplies.ToLine(record, platform) + "\n");
        }
    }


    /// <summary>Moves every queued record into the recent log and returns them, oldest first.</summary>
    public IReadOnlyList<LocationQueryRecord> Drain(LocationPushPlatform platform)
    {
        lock (this.sync)
        {
            if (!System.IO.Directory.Exists(directory))
                return [];

            if (File.Exists(this.QueuePath))
                File.Move(this.QueuePath, Path.Combine(directory, $"queue.{Guid.NewGuid():N}.draining"));

            // a drain interrupted before it finished leaves its file behind - picked up here
            var files = System.IO.Directory.GetFiles(directory, DrainingPattern);
            var drained = files
                .SelectMany(ReadLines)
                .OrderBy(x => x.At)
                .ToList();

            if (drained.Count > 0)
            {
                var recent = ReadLines(this.RecentPath)
                    .Concat(drained)
                    .TakeLast(Math.Max(recentLimit, 0))
                    .Select(x => LocationReplies.ToLine(x, platform))
                    .ToList();

                var temp = this.RecentPath + ".tmp";
                File.WriteAllLines(temp, recent);
                File.Move(temp, this.RecentPath, true);
            }
            foreach (var file in files)
                File.Delete(file);

            return drained;
        }
    }


    /// <summary>The recent log, newest first.</summary>
    public IReadOnlyList<LocationQueryRecord> GetRecent()
    {
        lock (this.sync)
            return ReadLines(this.RecentPath).Reverse().ToList();
    }


    static IEnumerable<LocationQueryRecord> ReadLines(string path)
    {
        if (!File.Exists(path))
            return [];

        return File
            .ReadAllLines(path)
            .Where(x => !String.IsNullOrWhiteSpace(x))
            .Select(LocationReplies.FromLine)
            .Where(x => x != null)
            .Select(x => x!)
            .ToList();
    }
}
