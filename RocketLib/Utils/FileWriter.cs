using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace RocketLib.Utils
{
    /// <summary>Writes text files on a background thread, so a slow disk never blocks the game.</summary>
    public static class FileWriter
    {
        private class PendingWrite
        {
            public string path;
            public string contents;
            public Action<Exception> onFailure;
        }

        private static readonly object writeLock = new object();
        private static readonly List<PendingWrite> pendingWrites = new List<PendingWrite>();
        private static readonly HashSet<string> unreadPaths = new HashSet<string>();
        private static readonly Queue<Action> failures = new Queue<Action>();
        private static Thread writer;

        /// <summary>
        /// Writes `contents` to `path` in the background after everything queued before it, replacing contents for the same file that still wait right before it, and calls the
        /// required `onFailure` on the main thread if the write fails or is refused because the file's last `Read` failed.
        /// </summary>
        public static void QueueWrite(string path, string contents, Action<Exception> onFailure)
        {
            path = Path.GetFullPath(path);
            lock (writeLock)
            {
                if (unreadPaths.Contains(path) && File.Exists(path))
                {
                    failures.Enqueue(() => onFailure(new IOException("The file couldn't be read when it was loaded, so it is left as it is.")));
                    return;
                }
                unreadPaths.Remove(path);
                if (pendingWrites.Count > 1 && pendingWrites[pendingWrites.Count - 1].path == path)
                {
                    pendingWrites.RemoveAt(pendingWrites.Count - 1);
                }
                if (pendingWrites.Count == 0)
                {
                    // Once the queue is empty, the old thread never takes the lock again
                    WaitForWrites();
                    // Under Proton, the thread pool's idle threads hold the game's exit for seconds
                    Thread thread = new Thread(WriteQueued);
                    thread.Start();
                    writer = thread;
                }
                pendingWrites.Add(new PendingWrite { path = path, contents = contents, onFailure = onFailure });
            }
        }

        /// <summary>
        /// Blocks until every queued write has finished, which a mod needs before it reads such a file other than with `Read`; the mod manager's Save and the game's quit do it.
        /// </summary>
        public static void WaitForWrites()
        {
            Thread thread;
            lock (writeLock)
            {
                thread = writer;
            }
            // On Windows, a callback queued to this thread ends Join early
            while (thread != null && !thread.Join(Timeout.Infinite)) { }
        }

        /// <summary>
        /// Returns the whole contents of `path`, trying again for about half a second while another program holds the file, and throws when it can't be read; if the file exists,
        /// writes queued to it then fail until a later read succeeds, and the next read tries only once.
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
                    try
                    {
                        // Not text: an XML file can declare an encoding of its own
                        MemoryStream contents = new MemoryStream(File.ReadAllBytes(path));
                        unreadPaths.Remove(path);
                        return contents;
                    }
                    catch (Exception e)
                    {
                        int error = Marshal.GetHRForException(e) & 0xFFFF;
                        if ((error != ERROR_SHARING_VIOLATION && error != ERROR_LOCK_VIOLATION) || elapsed.ElapsedMilliseconds >= 500 || unreadPaths.Contains(path))
                        {
                            // On Linux, File.Exists is true for a link to a missing file
                            if (!(e is FileNotFoundException || e is DirectoryNotFoundException))
                            {
                                unreadPaths.Add(path);
                            }
                            throw;
                        }
                    }
                }
                Thread.Sleep(50);
            }
        }

        internal static void RunFailureCallbacks()
        {
            for (int count = failures.Count; count > 0; count--)
            {
                Action callback;
                lock (writeLock)
                {
                    callback = failures.Count > 0 ? failures.Dequeue() : null;
                }
                callback?.Invoke();
            }
        }

        private static void WriteQueued()
        {
            while (true)
            {
                PendingWrite next;
                lock (writeLock)
                {
                    next = pendingWrites[0];
                }

                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(next.path));
                    int length = Encoding.UTF8.GetByteCount(next.contents);
                    // Emptying the file first would lose it if the game died before the write; spaces over the end of longer old contents still load if it dies before SetLength
                    // File.WriteAllBytes fails while another program reads the file, and contents that fit the buffer are cut off on a full disk without an error
                    using (FileStream stream = new FileStream(next.path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, 1))
                    {
                        byte[] bytes = Encoding.UTF8.GetBytes(next.contents + new string(' ', (int)System.Math.Max(0, stream.Length - length)));
                        stream.Write(bytes, 0, bytes.Length);
                        stream.SetLength(length);
                    }
                }
                catch (Exception ex)
                {
                    lock (writeLock)
                    {
                        failures.Enqueue(() => next.onFailure(ex));
                    }
                }
                lock (writeLock)
                {
                    pendingWrites.RemoveAt(0);
                    if (pendingWrites.Count == 0)
                    {
                        return;
                    }
                }
            }
        }
    }
}
