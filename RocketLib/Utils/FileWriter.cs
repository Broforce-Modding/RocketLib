using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace RocketLib.Utils
{
    /// <summary>Writes text files on a background thread, so a slow disk never blocks the game.</summary>
    public static class FileWriter
    {
        private class PendingWrite
        {
            public string contents;
            public Action<Exception> onFailure;
        }

        private static readonly object writeLock = new object();
        private static readonly Dictionary<string, PendingWrite> pendingWrites = new Dictionary<string, PendingWrite>();
        private static readonly Queue<Action> failures = new Queue<Action>();
        private static readonly HashSet<string> unreadPaths = new HashSet<string>();
        private static bool writerRunning;

        /// <summary>
        /// Queues `contents` to be written to `path` after this call returns, in place of any contents still waiting for that path, and calls `onFailure` on the main thread if the
        /// write fails.
        /// </summary>
        public static void QueueWrite(string path, string contents, Action<Exception> onFailure)
        {
            path = Path.GetFullPath(path);
            lock (writeLock)
            {
                if (unreadPaths.Contains(path))
                {
                    if (File.Exists(path))
                    {
                        failures.Enqueue(() => onFailure(new IOException("The file couldn't be read when it was loaded, so it is left as it is.")));
                        return;
                    }
                    unreadPaths.Remove(path);
                }
                pendingWrites[path] = new PendingWrite { contents = contents, onFailure = onFailure };
                if (writerRunning)
                {
                    return;
                }
                writerRunning = true;
            }

            // Under Proton, the thread pool's idle threads hold the game's exit for seconds
            new Thread(WriteQueued).Start();
        }

        /// <summary>
        /// Blocks until every queued write has finished, which a file needs before it is read back; the mod manager's Save and the game's quit already do this.
        /// </summary>
        public static void WaitForWrites()
        {
            lock (writeLock)
            {
                while (writerRunning)
                {
                    Monitor.Wait(writeLock);
                }
            }
        }

        /// <summary>
        /// Returns the whole contents of `path`, trying again for about half a second while another program holds the file, and throws when it can't be read; if the file exists,
        /// writes queued to it then fail until a later read succeeds.
        /// </summary>
        public static MemoryStream Read(string path)
        {
            const int ERROR_SHARING_VIOLATION = 32;
            const int ERROR_LOCK_VIOLATION = 33;
            path = Path.GetFullPath(path);
            WaitForWrites();
            Stopwatch elapsed = Stopwatch.StartNew();
            while (true)
            {
                lock (writeLock)
                {
                    unreadPaths.Remove(path);
                    try
                    {
                        // Not text: an XML file can declare an encoding of its own
                        return new MemoryStream(File.ReadAllBytes(path));
                    }
                    catch (Exception e)
                    {
                        // On Linux, File.Exists is true for a link to a missing file
                        if (!(e is FileNotFoundException || e is DirectoryNotFoundException))
                        {
                            unreadPaths.Add(path);
                        }
                        int error = Marshal.GetHRForException(e) & 0xFFFF;
                        if ((error != ERROR_SHARING_VIOLATION && error != ERROR_LOCK_VIOLATION) || elapsed.ElapsedMilliseconds >= 500)
                        {
                            throw;
                        }
                    }
                }
                Thread.Sleep(50);
            }
        }

        internal static void RunFailureCallbacks()
        {
            lock (writeLock)
            {
                for (int count = failures.Count; count > 0; count--)
                {
                    failures.Dequeue()();
                }
            }
        }

        private static void WriteQueued()
        {
            while (true)
            {
                KeyValuePair<string, PendingWrite> next;
                lock (writeLock)
                {
                    if (pendingWrites.Count == 0)
                    {
                        writerRunning = false;
                        Monitor.PulseAll(writeLock);
                        return;
                    }
                    next = pendingWrites.First();
                    pendingWrites.Remove(next.Key);
                }

                string path = next.Key;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllText(path, next.Value.contents);
                }
                catch (Exception ex)
                {
                    lock (writeLock)
                    {
                        failures.Enqueue(() => next.Value.onFailure(ex));
                    }
                }
            }
        }
    }
}
