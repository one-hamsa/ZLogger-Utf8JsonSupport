using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using UnityEngine;
using ZLogger.Bridge;
using ZLogger.Entries;
using Debug = UnityEngine.Debug;

namespace ZLogger
{
    public class AsyncStreamLineMessageWriter : IAsyncLogProcessor, IAsyncDisposable
    {
        readonly byte[] newLine;
        readonly bool crlf;
        readonly byte newLine1;
        readonly byte newLine2;

        readonly Stream stream;
        readonly Channel<IZLoggerEntry> channel;
        readonly Task writeLoop;
        readonly ZLoggerOptions options;
        readonly CancellationTokenSource cancellationTokenSource;

        public static bool ignoreDelay = false;

        public AsyncStreamLineMessageWriter(Stream stream, ZLoggerOptions options)
        {
            this.newLine = Encoding.UTF8.GetBytes(Environment.NewLine);
            this.cancellationTokenSource = new CancellationTokenSource();
            if (newLine.Length == 1)
            {
                // cr or lf
                this.newLine1 = newLine[0];
                this.newLine2 = default;
                this.crlf = false;
            }
            else
            {
                // crlf(windows)
                this.newLine1 = newLine[0];
                this.newLine2 = newLine[1];
                this.crlf = true;
            }

            this.options = options;
            this.stream = stream;
            this.channel = Channel.CreateUnbounded<IZLoggerEntry>(new UnboundedChannelOptions
            {
                AllowSynchronousContinuations = false, // always should be in async loop.
                SingleWriter = false,
                SingleReader = true,
            });

            // DisposeAsync awaits the loop itself: a faulted-only continuation completes as canceled
            // when the loop ends normally, and awaiting that throws on every dispose.
            this.writeLoop = Task.Run(WriteLoop);
            this.writeLoop.ContinueWith(t =>
            {
                if (t.IsFaulted && t.Exception != null)
                {
                    // Log but don't crash
                    Debug.LogException(t.Exception);
                }
            }, TaskContinuationOptions.OnlyOnFaulted);
            RegisterForSummaries(this);
        }

        private const bool ENABLE_SPAM_DROPPER  = true;
        private const bool DEBUG_SPAM           = false;
        private const uint LIMIT_IN             = 200;
        private const uint LIMIT_OUT            = 150;
        private const uint POSTS_SECONDS_WINDOW = 5;
        private       bool isSpamming;
        private       bool didDrop;

        private readonly ConcurrentDictionary<LogLevel, int> dropSummary = new(new KeyValuePair<LogLevel, int>[]
        {
            new(LogLevel.Trace, 0),
            new(LogLevel.Debug, 0),
            new(LogLevel.Information, 0),
            new(LogLevel.Warning, 0),
            new(LogLevel.Error, 0),
            new(LogLevel.Critical, 0),
            new(LogLevel.None, 0),
        });

        // Post times inside the spam window, oldest first, as UTC ticks. A ring under lockObject: the
        // count never passes LIMIT_IN, since a spamming writer adds nothing until the window drains.
        private readonly long[] postTimes = new long[LIMIT_IN + 1];
        private          int    postTimesHead;
        private          int    postTimesCount;
        private readonly ArrayBufferWriter<byte> bufferWriterForDebugSpamMsg = new();

        // Hashes of distinct messages already let through during the current spam episode, so the
        // spam dropper never truncates a unique message — only its repeats are dropped. Guarded by
        // lockObject (touched from Post and from the spam-exit transition), cleared when spam ends.
        private readonly HashSet<long> seenDuringSpam = new();
        private long queuedEntries;
        private long flushedEntries;
        public long queuedEntryCount => Interlocked.Read(ref queuedEntries);
        public long flushedEntryCount => Interlocked.Read(ref flushedEntries);

        private static readonly object lockObject = new();

        [MethodImpl(MethodImplOptions.AggressiveInlining), HideInCallstack]
        public void Post(IZLoggerEntry log)
        {
#pragma warning disable 162
            if (!ENABLE_SPAM_DROPPER)
            {
                TryEnqueue(log);
                return;
            }
#pragma warning restore 162

            lock (lockObject)
            {
                CheckPostsTimesAndSetIsSpamming();

                if (isSpamming)
                {
                    if (DEBUG_SPAM)
                    {
#pragma warning disable 162
                        var logInfo = new LogInfo(
                            log.LogInfo.LogId,
                            "ZLogger",
                            log.LogInfo.Timestamp,
                            log.LogInfo.LogLevel,
                            log.LogInfo.EventId,
                            log.LogInfo.Exception
                        );

                        bufferWriterForDebugSpamMsg.Clear();
                        bufferWriterForDebugSpamMsg.Write(Encoding.UTF8.GetBytes("\""));
                        log.FormatUtf8(bufferWriterForDebugSpamMsg, new(), null);
                        bufferWriterForDebugSpamMsg.Write(Encoding.UTF8.GetBytes("\""));
                        string logStr = Encoding.UTF8.GetString(bufferWriterForDebugSpamMsg.WrittenSpan);

                        IZLoggerEntry? entry =
                            FormatLogState<object, int, int, int, int, int, int, int, bool, int, string>.Factory(
                                new(
                                    null,
                                    "LOG DROPPED {9}, postTimes.Count {8} did Drop: {7}. Dropping: ({0}) Trace. ({1}) Debug. ({2})  Information. ({3})  Warning. ({4})  Error. ({5})  Critical. ({6})  None",
                                    dropSummary[LogLevel.Trace],
                                    dropSummary[LogLevel.Debug],
                                    dropSummary[LogLevel.Information],
                                    dropSummary[LogLevel.Warning],
                                    dropSummary[LogLevel.Error],
                                    dropSummary[LogLevel.Critical],
                                    dropSummary[LogLevel.None],
                                    didDrop,
                                    postTimesCount,
                                    logStr
                                ),
                                logInfo
                            );

                        TryEnqueue(entry);
#pragma warning restore 162
                    }

                    if (log.LogInfo.LogLevel is not LogLevel.Trace) {
                        // Truncation must not lose unique messages: let the first occurrence of each
                        // distinct message through and only drop the repeats (the actual spam). A
                        // unique error buried in a spam burst therefore still reaches the log.
                        if (seenDuringSpam.Add(ComputeMessageHash(log)))
                        {
                            TryEnqueue(log);
                        }
                        else
                        {
                            dropSummary[log.LogInfo.LogLevel]++;
                            didDrop = true;
                        }
                    }
                }
                else
                {
                    var info = log.LogInfo;
                    if (TryEnqueue(log) && info.LogLevel is not LogLevel.Trace)
                        AddPostTime(info.Timestamp);
                }
            }
        }

        private bool TryEnqueue(IZLoggerEntry entry)
        {
            if (!channel.Writer.TryWrite(entry))
                return false;

            Interlocked.Increment(ref queuedEntries);
            return true;
        }

        // Stable identity for a log entry, used to dedup repeats during spam mode. Formats the
        // message into the reusable buffer (no per-call string allocation) and FNV-1a hashes the
        // bytes together with the level, so two distinct messages map to different keys. Must be
        // called under lockObject (it mutates the shared buffer writer).
        private long ComputeMessageHash(IZLoggerEntry log)
        {
            bufferWriterForDebugSpamMsg.Clear();
            log.FormatUtf8(bufferWriterForDebugSpamMsg, new(), null);
            var span = bufferWriterForDebugSpamMsg.WrittenSpan;

            const ulong fnvOffsetBasis = 14695981039346656037;
            const ulong fnvPrime       = 1099511628211;

            ulong hash = fnvOffsetBasis;
            hash = (hash ^ (byte)log.LogInfo.LogLevel) * fnvPrime;
            for (int i = 0; i < span.Length; i++)
                hash = (hash ^ span[i]) * fnvPrime;

            return unchecked((long)hash);
        }

        private bool CheckPostsTimesAndSetIsSpamming()
        {
            // fixes the issue where seeing summary without the actual logs
            // maybe we can put the lock further down the PostTimesCheck method
            lock (lockObject)
            {
                bool? spamming = PostsTimesCheck();
                if (spamming.HasValue)
                    lock (lockObject)
                    {
                        bool wasSpamming = isSpamming;
                        isSpamming = spamming.Value;
                        // End of a spam episode: forget the messages we let through so the next
                        // episode starts fresh (and the dedup set doesn't grow without bound).
                        if (wasSpamming && !isSpamming)
                            seenDuringSpam.Clear();
                    }

                return isSpamming;
            }
        }

        /// <summary>
        /// Drops the post times that fell out of the window <see cref="POSTS_SECONDS_WINDOW"/> and judges the rest.
        /// </summary>
        /// <returns>
        /// <ul>
        /// <li> True if passed the spamming rate top limit <see cref="LIMIT_IN"/> </li>
        /// <li> False if under the minimum to get out of spamming mode <see cref="LIMIT_OUT"/> </li>
        /// <li> Null if still in the gray area (not spamming, but not out of spamming mode) </li>
        /// </ul>
        /// </returns>
        private bool? PostsTimesCheck()
        {
            long cutoff = DateTimeOffset.Now.UtcTicks - TimeSpan.TicksPerSecond * POSTS_SECONDS_WINDOW;
            while (postTimesCount > 0 && postTimes[postTimesHead] < cutoff)
            {
                postTimesHead = (postTimesHead + 1) % postTimes.Length;
                postTimesCount--;
            }

            if (postTimesCount >= LIMIT_IN) return true;

            if (postTimesCount <= LIMIT_OUT) return false;

            return null;
        }

        // Under lockObject. A full ring drops its oldest entry, which the next check would drop anyway.
        private void AddPostTime(DateTimeOffset postTime)
        {
            if (postTimesCount == postTimes.Length)
            {
                postTimesHead = (postTimesHead + 1) % postTimes.Length;
                postTimesCount--;
            }
            postTimes[(postTimesHead + postTimesCount) % postTimes.Length] = postTime.UtcTicks;
            postTimesCount++;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void AppendLine(StreamBufferWriter writer)
        {
            if (writer.TryGetForNewLine(out var buffer, out var index))
            {
                if (crlf)
                {
                    buffer[index] = newLine1;
                    buffer[index + 1] = newLine2;
                    writer.Advance(2);
                }
                else
                {
                    buffer[index] = newLine1;
                    writer.Advance(1);
                }
            }
            else
            {
                var span = writer.GetSpan(newLine.Length);
                newLine.CopyTo(span);
            }
        }

        private static object allThreadsLock = new();

        // Drains every queued entry into the stream buffer, then flushes once - paced to FlushRate,
        // so a burst costs one flush and one delay instead of one per entry. The entries' own
        // formatting stays under allThreadsLock.
        async Task WriteLoop()
        {
            var writer = new StreamBufferWriter(stream);
            var reader = channel.Reader;
            var sw = Stopwatch.StartNew();
            IZLoggerEntry? value = default;
            try
            {
                while (await reader.WaitToReadAsync().ConfigureAwait(false))
                {
                    LogInfo info = default;
                    int drainedEntries = 0;
                    try
                    {
                        while (reader.TryRead(out value))
                        {
                            drainedEntries++;
                            // XXX this solves the problem of corruption when alternating threads but I'm not sure why (OP)
                            lock (allThreadsLock)
                            {
                                info = value.LogInfo;

                                // OP: try to rewrite event id from payload if exists (see ILogEvent.cs)
                                var payload = value.GetPayload();
                                if (payload is ILogEvent logEvent)
                                    value.LogInfo = info.WithEventId(logEvent.GetEventId());

                                if (options.EnableStructuredLogging)
                                {
                                    var jsonWriter = options.GetThreadStaticUtf8JsonWriter(writer);
                                    try
                                    {
                                        jsonWriter.WriteStartObject();

                                        value.FormatUtf8(writer, options, jsonWriter);
                                        value.Return();

                                        jsonWriter.WriteEndObject();
                                        jsonWriter.Flush();
                                    }
                                    finally
                                    {
                                        jsonWriter.Reset();
                                    }
                                }
                                else
                                {
                                    value.FormatUtf8(writer, options, null);
                                    value.Return();
                                }

                                AppendLine(writer);
                            }

                            info = default;
                        }
                    }
                    catch (Exception ex)
                    {
                        try
                        {
                            if (options.InternalErrorLogger != null)
                            {
                                options.InternalErrorLogger(info, ex, value);
                            }
                            else
                            {
                                Console.WriteLine(ex);
                            }
                        }
                        catch { }
                    }

                    if (options.FlushRate != null && !ignoreDelay && !cancellationTokenSource.IsCancellationRequested)
                    {
                        sw.Stop();
                        var sleepTime = options.FlushRate.Value - sw.Elapsed;
                        if (sleepTime > TimeSpan.Zero)
                        {
                            try
                            {
                                await Task.Delay(sleepTime, cancellationTokenSource.Token)
                                    .ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                            }
                        }
                    }

                    writer.Flush();
                    Interlocked.Add(ref flushedEntries, drainedEntries);

                    sw.Reset();
                    sw.Start();
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                try
                {
                    writer.Flush();
                }
                catch
                {
                    // ignored
                }
            }
        }

        // One timer for every live writer: each instance used to run its own 100 ms delay loop, and a
        // session has over a dozen writers, so the timers alone were a steady allocation stream.
        private static readonly List<AsyncStreamLineMessageWriter> liveWriters = new();
        private static Task? sharedSummaryLoop;
        private static CancellationTokenSource? sharedSummaryCancellation;

        private static void RegisterForSummaries(AsyncStreamLineMessageWriter writer)
        {
            lock (lockObject)
            {
                liveWriters.Add(writer);
                if (sharedSummaryLoop != null)
                    return;

                var cancellation = new CancellationTokenSource();
                sharedSummaryCancellation = cancellation;
                sharedSummaryLoop = Task.Run(() => SharedSummaryLoop(cancellation.Token));
            }
        }

        private static void UnregisterForSummaries(AsyncStreamLineMessageWriter writer)
        {
            lock (lockObject)
            {
                liveWriters.Remove(writer);
                if (liveWriters.Count > 0)
                    return;

                sharedSummaryCancellation?.Cancel();
                sharedSummaryCancellation = null;
                sharedSummaryLoop = null;
            }
        }

        private static async Task SharedSummaryLoop(CancellationToken cancellationToken)
        {
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken)
                        .ConfigureAwait(false);

                    lock (lockObject)
                    {
                        for (int i = 0; i < liveWriters.Count; i++)
                            liveWriters[i].WriteDropSummaryIfNeeded();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // expected when the last writer is disposed
            }
            catch (Exception ex)
            {
                try
                {
                    Console.WriteLine(ex);
                }
                catch { }
            }
        }

        // Once a spam episode is over, reports what it dropped as one Critical entry. Under lockObject.
        private void WriteDropSummaryIfNeeded()
        {
            if (!didDrop) return;

            try
            {
                CheckPostsTimesAndSetIsSpamming();
            }
            catch
            {
                // ignored
            }

            if (isSpamming) return;

            // create summary log entry
            try
            {
                int logId = Interlocked.Increment(ref AsyncProcessZLogger.globalLogId);

                Exception? exception = null; // can add an exception new Exception("Log spamming detected")
                var logInfo = new LogInfo(
                    logId,
                    "ZLogger",
                    DateTimeOffset.Now,
                    LogLevel.Critical,
                    new EventId(0),
                    exception
                );

                int droppedCount = dropSummary[LogLevel.Critical]
                                   + dropSummary[LogLevel.Error]
                                   + dropSummary[LogLevel.Warning]
                                   + dropSummary[LogLevel.Information]
                                   + dropSummary[LogLevel.Debug]
                                   + dropSummary[LogLevel.Trace];

                IZLoggerEntry? entry =
                    FormatLogState<object, int, int, int, int, int, int, int, uint, uint>.Factory(
                        new
                        (
                            null,
                            "Truncated {0} log messages (Critical: {1}, Error: {2}, Warning: {3}, Information: {4}, Debug: {5}, Trace: {6}) because had more than {7} logs in {8} seconds",
                            droppedCount,
                            dropSummary[LogLevel.Critical],
                            dropSummary[LogLevel.Error],
                            dropSummary[LogLevel.Warning],
                            dropSummary[LogLevel.Information],
                            dropSummary[LogLevel.Debug],
                            dropSummary[LogLevel.Trace],
                            LIMIT_IN,
                            POSTS_SECONDS_WINDOW
                        ),
                        logInfo
                    );

                TryEnqueue(entry);

                // reset drop summary
                foreach (var key in dropSummary.Keys)
                {
                    dropSummary[key] = 0;
                }
            }
            catch (Exception ex)
            {
                try
                {
                    if (options.InternalErrorLogger != null)
                    {
                        options.InternalErrorLogger(default, ex, null);
                    }
                    else
                    {
                        Console.WriteLine(ex);
                    }
                }
                catch { }
            }
            finally
            {
                didDrop = false;
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                channel.Writer.Complete();
                cancellationTokenSource.Cancel();
                UnregisterForSummaries(this);
                await writeLoop.ConfigureAwait(false);
            }
            finally
            {
                this.stream.Dispose();
            }
        }
    }
}
