#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using UnityEngine;

namespace Framedash
{
    /// <summary>
    /// Stores unsent telemetry so app shutdowns and transient network failures do
    /// not lose the whole in-memory queue. Implementations must stay fail-safe:
    /// every method swallows its own I/O errors and returns a status instead of
    /// throwing, so a disk problem can never disrupt the game.
    /// </summary>
    public interface IPersistenceProvider
    {
        TelemetryEvent[] Load();

        bool Save(TelemetryEvent[]? events);

        bool Append(TelemetryEvent[]? events);

        bool DropOldest(int count);

        bool Clear();
    }

    public sealed class NullPersistence : IPersistenceProvider
    {
        public TelemetryEvent[] Load() => Array.Empty<TelemetryEvent>();
        public bool Save(TelemetryEvent[]? events) => true;
        public bool Append(TelemetryEvent[]? events) => true;
        public bool DropOldest(int count) => true;
        public bool Clear() => true;
    }

    // Internal so the public IPersistenceProvider contract stays unchanged.
    internal interface IQueueFile
    {
        bool TryLoad(out TelemetryEvent[] events);

        bool Append(TelemetryEvent[]? events, bool wholeOnly, out int accepted, out int existingCount);
    }

    /// <summary>
    /// File-backed persistence provider. The queue is stored as a single
    /// hand-written binary file (no JSON/codegen dependency, matching the SDK's
    /// hand-written Protobuf style) and rewritten atomically (temp file + replace)
    /// on every mutation. Engine-independent apart from <see cref="DefaultQueueFilePath"/>:
    /// the path-injecting constructor uses only System.IO, so it is unit-tested
    /// under NextUnit with a temp path.
    /// </summary>
    public sealed class FilePersistence : IPersistenceProvider, IQueueFile
    {
        /// <summary>
        /// Hard cap on the persisted queue length. Matches the UE5 SDK
        /// (FramedashConstants::MaxPersistedEvents). Appending beyond this drops the
        /// incoming events so the on-disk queue cannot grow without bound.
        /// </summary>
        public const int MaxPersistedEvents = 1000;

        // Serializes concurrent file access. Append/DropOldest are read-modify-write, so
        // the whole sequence must hold the lock to avoid interleaved rewrites. Static so
        // it protects the FILE, not a single instance: a Shutdown-then-Initialize creates
        // a new FilePersistence over the same queue file while a prior flush may still be
        // writing to it, and both must serialize (matches the UE5 SDK's file-level lock).
        private static readonly object _fileLock = new object();
        private static readonly HashSet<string> _claimedQueues = new HashSet<string>(StringComparer.Ordinal);
        private readonly string _queueFilePath;
        // A file that could not be read at load may hold events that were never restored, so
        // nothing is written over it for the rest of this instance's life. A later read failure
        // fails only that operation, which writes nothing; the next operation reads again.
        private bool _readFailed;
        private bool _closed;
        private string? _claimKey;
        private FileStream? _lockStream;

        public FilePersistence(string queueFilePath)
        {
            _queueFilePath = queueFilePath;
        }

        /// <summary>
        /// Default queue location under Unity's per-user persistent data directory,
        /// partitioned by a stable hash of the ingest configuration (endpoint + API key)
        /// so switching project/environment between runs cannot resend a prior
        /// configuration's events to a new one. This is the only engine-coupled member;
        /// kept out of the constructor so the rest of the class is engine-independent and
        /// unit-testable.
        /// </summary>
        public static string DefaultQueueFilePath(string? configDiscriminator)
        {
            string hash = StableHashHex(configDiscriminator ?? "");
            return Path.Combine(Application.persistentDataPath, "Framedash", $"offline-queue-{hash}.bin");
        }

        // FNV-1a 32-bit over UTF-8: a stable (cross-run, cross-platform) non-cryptographic
        // hash for the queue filename. Not security-sensitive -- it only partitions queue
        // files by configuration; the API key is never written, only mixed into the hash.
        private static string StableHashHex(string value)
        {
            const uint offsetBasis = 2166136261u;
            const uint prime = 16777619u;
            uint hash = offsetBasis;
            foreach (byte b in System.Text.Encoding.UTF8.GetBytes(value))
            {
                hash ^= b;
                hash *= prime;
            }
            return hash.ToString("x8");
        }

        public TelemetryEvent[] Load()
        {
            TryLoad(out TelemetryEvent[] events);
            return events;
        }

        bool IQueueFile.TryLoad(out TelemetryEvent[] events) => TryLoad(out events);

        internal bool TryLoad(out TelemetryEvent[] events)
        {
            using (SdkLog.Hold())
            lock (_fileLock)
            {
                DeleteStaleTempFiles();
                if (ReadQueue(out events)) return true;
                _readFailed = true;
                SdkLog.Warning("[Framedash] The offline queue could not be read; it is kept and not written this session.");
                return false;
            }
        }

        public bool Save(TelemetryEvent[]? events)
        {
            using (SdkLog.Hold())
            lock (_fileLock)
            {
                if (_readFailed || _closed) return false;
                return SaveToDisk(events);
            }
        }

        public bool Append(TelemetryEvent[]? events)
        {
            if (!Append(events, out int accepted, out _)) return false;
            int dropped = (events?.Length ?? 0) - accepted;
            if (dropped > 0)
                SdkLog.Warning($"[Framedash] Offline queue full. Dropped {dropped} newest event(s) instead of persisting them.");
            return true;
        }

        bool IQueueFile.Append(TelemetryEvent[]? events, bool wholeOnly, out int accepted, out int existingCount)
            => Append(events, wholeOnly, out accepted, out existingCount);

        internal bool Append(TelemetryEvent[]? events, out int accepted, out int existingCount)
            => Append(events, wholeOnly: false, out accepted, out existingCount);

        // Acks address the head by position, so a full queue refuses incoming events, never the
        // head. A possibly delivered envelope is kept whole: a split part gets a new dedup token.
        internal bool Append(TelemetryEvent[]? events, bool wholeOnly, out int accepted, out int existingCount)
        {
            accepted = 0;
            existingCount = -1;
            using (SdkLog.Hold())
            lock (_fileLock)
            {
                if (_closed || !ReadQueue(out TelemetryEvent[] existing)) return false;
                existingCount = existing.Length;
                if (events == null || events.Length == 0) return true;

                int kept = Math.Min(Math.Max(0, MaxPersistedEvents - existing.Length), events.Length);
                if (wholeOnly && kept < events.Length) kept = 0;
                if (kept == 0) return true;

                var merged = new TelemetryEvent[existing.Length + kept];
                Array.Copy(existing, merged, existing.Length);
                Array.Copy(events, 0, merged, existing.Length, kept);
                if (!SaveToDisk(merged)) return false;
                accepted = kept;
                return true;
            }
        }

        public bool DropOldest(int count)
        {
            if (count <= 0) return true;

            using (SdkLog.Hold())
            lock (_fileLock)
            {
                if (_closed || !ReadQueue(out TelemetryEvent[] existing)) return false;
                if (existing.Length == 0) return true;
                if (count >= existing.Length) return ClearFromDisk();

                var remaining = new TelemetryEvent[existing.Length - count];
                Array.Copy(existing, count, remaining, 0, remaining.Length);
                return SaveToDisk(remaining);
            }
        }

        public bool Clear()
        {
            using (SdkLog.Hold())
            lock (_fileLock)
            {
                if (_readFailed || _closed) return false;
                return ClearFromDisk();
            }
        }

        // After the discarding shutdown, a write left over from its session would recreate what
        // the caller asked to delete.
        internal void Close()
        {
            using (SdkLog.Hold())
            lock (_fileLock) _closed = true;
        }

        // Without the writer claim the file may belong to another running instance, so it is kept.
        internal bool DeleteUnderClaim()
        {
            if (!TryClaimWriter()) return false;
            try
            {
                return Purge();
            }
            finally
            {
                ReleaseWriter();
            }
        }

        // Clear() refuses after a failed read so that an unreadable queue is kept for the next run;
        // a withdrawn consent is the opposite instruction. Unlike DeleteStaleTempFiles it does not
        // spare a live writer's temp: the caller holds the writer claim.
        internal bool Purge()
        {
            using (SdkLog.Hold())
            lock (_fileLock)
            {
                if (!TryListStoredFiles(_queueFilePath, out string[] stored)) return false;
                bool deleted = true;
                foreach (string path in stored)
                {
                    try
                    {
                        File.Delete(path);
                    }
                    catch (Exception)
                    {
                        deleted = false;
                    }
                }
                return deleted && TryListStoredFiles(_queueFilePath, out stored) && stored.Length == 0;
            }
        }

        // File.Exists and Directory.Exists also answer false when the path cannot be checked, so
        // absence is taken only from a listing that succeeded. The caller holds the claim, whose file
        // is in this directory, so a missing directory means the storage became unavailable.
        internal static bool TryListStoredFiles(string queueFilePath, out string[] stored)
        {
            stored = Array.Empty<string>();
            try
            {
                string fullPath = Path.GetFullPath(queueFilePath);
                string? directory = Path.GetDirectoryName(fullPath);
                if (string.IsNullOrEmpty(directory)) return false;
                string queueName = Path.GetFileName(fullPath);
                // Case is ignored here, not by a platform-dependent pattern: a case-insensitive file system opens any case.
                stored = Array.FindAll(Directory.GetFiles(directory), path =>
                {
                    string name = Path.GetFileName(path);
                    return string.Equals(name, queueName, StringComparison.OrdinalIgnoreCase) || IsTempName(name, queueName);
                });
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // Only the names TempPathFor writes: "<queue>.tmp" and "<queue>.<pid>.tmp".
        private static bool IsTempName(string name, string queueName)
        {
            if (string.Equals(name, queueName + ".tmp", StringComparison.OrdinalIgnoreCase)) return true;
            int start = queueName.Length + 1;
            int length = name.Length - start - ".tmp".Length;
            if (length <= 0 || !name.StartsWith(queueName + ".", StringComparison.OrdinalIgnoreCase)
                || !name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) return false;
            for (int i = start; i < start + length; i++)
            {
                if (name[i] < '0' || name[i] > '9') return false;
            }
            return true;
        }

        // Positional acks assume one writer per queue file. Two processes sharing
        // persistentDataPath (editor clones, a second desktop instance) would otherwise restore
        // the same prefix and delete each other's unsent events. The exclusive open keeps
        // processes apart only where the runtime maps FileShare.None to an OS-level lock.
        internal bool TryClaimWriter()
        {
            if (_claimKey != null) return true;
            string key;
            try
            {
                key = Path.GetFullPath(_queueFilePath);
            }
            catch (Exception)
            {
                key = _queueFilePath;
            }

            lock (_claimedQueues)
            {
                if (!_claimedQueues.Add(key)) return false;
            }
            try
            {
                string? directory = Path.GetDirectoryName(_queueFilePath);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                _lockStream = new FileStream(_queueFilePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                _claimKey = key;
                return true;
            }
            catch (Exception)
            {
                lock (_claimedQueues) _claimedQueues.Remove(key);
                return false;
            }
        }

        internal void ReleaseWriter()
        {
            if (_claimKey == null) return;
            try
            {
                _lockStream?.Dispose();
            }
            catch (Exception)
            {
            }
            _lockStream = null;
            lock (_claimedQueues) _claimedQueues.Remove(_claimKey);
            _claimKey = null;
        }


        // Process is unsupported on some players (iOS, WebGL); a failed PID lookup must
        // only lose the per-process temp name, not disable persistence.
        private static string TempPathFor(string queueFilePath)
        {
            try
            {
                return queueFilePath + "." + System.Diagnostics.Process.GetCurrentProcess().Id + ".tmp";
            }
            catch (Exception)
            {
                return queueFilePath + ".tmp";
            }
        }

        // A temp name carries its writer's PID. A live process's temp may be mid-write, while this
        // process's own temp cannot be: every write holds _fileLock.
        private void DeleteStaleTempFiles()
        {
            try
            {
                string? directory = Path.GetDirectoryName(Path.GetFullPath(_queueFilePath));
                if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return;
                string prefix = Path.GetFileName(_queueFilePath) + ".";
                string ownTemp = Path.GetFileName(TempPathFor(_queueFilePath));
                foreach (string path in Directory.GetFiles(directory, prefix + "*"))
                {
                    string name = Path.GetFileName(path);
                    if (!name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(".tmp", StringComparison.Ordinal)) continue;
                    if (name != ownTemp && !IsDeadWriterTemp(name, prefix)) continue;
                    try
                    {
                        File.Delete(path);
                    }
                    catch (Exception)
                    {
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        private static bool IsDeadWriterTemp(string name, string prefix)
        {
            int pidLength = name.Length - prefix.Length - ".tmp".Length;
            if (pidLength <= 0) return false;
            if (!int.TryParse(name.Substring(prefix.Length, pidLength), NumberStyles.None, CultureInfo.InvariantCulture, out int pid)) return false;
            try
            {
                using (System.Diagnostics.Process.GetProcessById(pid)) return false;
            }
            catch (ArgumentException)
            {
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private bool SaveToDisk(TelemetryEvent[]? events)
        {
            if (events == null || events.Length == 0) return ClearFromDisk();

            string tempPath = TempPathFor(_queueFilePath);
            try
            {
                string? directory = Path.GetDirectoryName(_queueFilePath);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

                byte[] bytes = OfflineQueueCodec.Serialize(events);

                // Write to a temp file then swap it in atomically, so a crash at any
                // point keeps either the previous good queue or the new one -- never a
                // half-written or missing file. File.Replace is the atomic swap when a
                // queue already exists; a plain Move covers the first write (nothing to
                // lose yet). Deleting the old file before the move would open a window
                // where a crash loses the only good copy.
                File.WriteAllBytes(tempPath, bytes);
                if (File.Exists(_queueFilePath))
                    File.Replace(tempPath, _queueFilePath, destinationBackupFileName: null);
                else
                    File.Move(tempPath, _queueFilePath);
                return true;
            }
            catch (Exception e)
            {
                // Best-effort: remove the temp file so a failed swap does not leak one
                // per attempt across runs.
                try { if (File.Exists(tempPath)) File.Delete(tempPath); }
                catch {   }
                SdkLog.Warning($"[Framedash] Failed to write offline queue: {e.Message}");
                return false;
            }
        }

        private bool ClearFromDisk()
        {
            try
            {
                if (File.Exists(_queueFilePath)) File.Delete(_queueFilePath);
                return true;
            }
            catch (Exception e)
            {
                SdkLog.Warning($"[Framedash] Failed to clear offline queue: {e.Message}");
                return false;
            }
        }

        private bool ReadQueue(out TelemetryEvent[] events)
        {
            events = Array.Empty<TelemetryEvent>();
            if (_readFailed) return false;
            if (!File.Exists(_queueFilePath)) return true;

            byte[]? bytes = null;
            try
            {
                using (var stream = File.OpenRead(_queueFilePath))
                {
                    long size = stream.Length;
                    if (size <= OfflineQueueCodec.MaxFileBytes)
                    {
                        using (var reader = new BinaryReader(stream))
                            bytes = reader.ReadBytes(checked((int)size));
                        if (bytes.Length != size) throw new EndOfStreamException();
                    }
                }
                if (bytes == null)
                {
                    SdkLog.Warning("[Framedash] Ignoring an offline queue larger than any queue this SDK writes.");
                    TryDelete();
                    return true;
                }
            }
            catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException)
            {
                return true;
            }
            catch (Exception e)
            {
                SdkLog.Warning($"[Framedash] Failed to read the offline queue: {e.Message}");
                return false;
            }

            try
            {
                events = OfflineQueueCodec.Deserialize(bytes);
                return true;
            }
            catch (Exception e)
            {
                // A corrupt/incompatible file is never the game's problem: discard it
                // so it cannot wedge every future load, and start with an empty queue.
                SdkLog.Warning($"[Framedash] Ignoring unreadable offline queue: {e.Message}");
                TryDelete();
                return true;
            }
        }

        private void TryDelete()
        {
            try
            {
                if (File.Exists(_queueFilePath)) File.Delete(_queueFilePath);
            }
            catch
            {
            }
        }

    }
}
