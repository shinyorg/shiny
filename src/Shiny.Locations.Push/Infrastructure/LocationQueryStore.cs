using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace Shiny.Locations.Infrastructure;


/// <summary>
/// The answered-query log, as JSON lines in one folder (the app group container on iOS, app files on Android).
/// <list type="bullet">
/// <item><c>queue.jsonl</c> - records not yet raised through OnReplied. The iOS extension appends here.</item>
/// <item><c>recent.jsonl</c> - the last N records, oldest first, behind GetRecentQueries.</item>
/// </list>
/// The app and the iOS extension (ShinyLocationPushCore.swift) take an exclusive <c>flock</c> on <c>queue.lock</c>
/// around every append and drain, so an append never lands in a queue file the app has already read. Each record is
/// one write of one line; a writer that finds the file not ending in a newline (an append cut short when the
/// extension was killed) starts on a new line, so a torn line is skipped on its own without taking the next record
/// with it. The app drains by renaming the queue first, so a drain interrupted part way is picked up by the next.
/// </summary>
sealed class LocationQueryStore(string directory, int recentLimit)
{
    const string QueueFile = "queue.jsonl";
    const string DrainingPattern = "queue.*.draining";
    const string RecentFile = "recent.jsonl";

    // the extension holds the lock for one small write; anything longer is a stuck or crashed holder
    internal static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(2);

    readonly object sync = new();

    public string Directory => directory;
    string QueuePath => Path.Combine(directory, QueueFile);
    string RecentPath => Path.Combine(directory, RecentFile);
    string LockPath => Path.Combine(directory, LocationPushWire.QueueLockFileName);


    public void Enqueue(LocationQueryRecord record, LocationPushPlatform platform)
    {
        var line = Encoding.UTF8.GetBytes(LocationReplies.ToLine(record, platform) + "\n");
        lock (this.sync)
        {
            System.IO.Directory.CreateDirectory(directory);
            using var _ = this.LockQueue();
            AppendLine(this.QueuePath, line);
        }
    }


    /// <summary>Moves every queued record into the recent log and returns them, oldest first.</summary>
    public IReadOnlyList<LocationQueryRecord> Drain(LocationPushPlatform platform)
    {
        lock (this.sync)
        {
            if (!System.IO.Directory.Exists(directory))
                return [];

            using var _ = this.LockQueue();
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


    /// <summary>
    /// Takes the exclusive queue lock shared with the iOS extension. .NET opens a <see cref="FileShare.None"/> file
    /// with <c>flock(LOCK_EX | LOCK_NB)</c> on Unix - the same lock the extension blocks on - and refuses with an
    /// <see cref="IOException"/> while the extension holds it, so this retries until <see cref="LockTimeout"/>.
    /// </summary>
    internal IDisposable LockQueue()
    {
        var path = this.LockPath;
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (elapsed.Elapsed < LockTimeout)
            {
                Thread.Sleep(10);
            }
        }
    }


    static void AppendLine(string path, byte[] line)
    {
        using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        var bytes = line;
        if (stream.Length > 0)
        {
            stream.Seek(-1, SeekOrigin.End);
            if (stream.ReadByte() != '\n')
                bytes = [(byte)'\n', .. line];
        }
        stream.Seek(0, SeekOrigin.End);
        stream.Write(bytes);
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
