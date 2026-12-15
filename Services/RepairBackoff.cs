using Playnite.SDK;
using System;
using System.Collections.Generic;
using System.IO;
using System.Web.Script.Serialization;

namespace MediaAudit
{
    // Only touched by the single background repair worker.
    internal sealed class RepairBackoff
    {
        private static readonly int[] Days = { 1, 3, 7, 14, 30 };
        private readonly string _path;
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = 16000000 };
        private readonly Dictionary<string, Retry> _entries = new Dictionary<string, Retry>();
        private bool _dirty;
        internal bool Available { get; private set; } = true;

        private sealed class Retry
        {
            public int Failures { get; set; }
            public long NextUtcTicks { get; set; }
        }

        internal RepairBackoff(string path)
        {
            _path = path;
            try
            {
                var saved = _json.Deserialize<Dictionary<string, Retry>>(File.ReadAllText(path));
                if (saved == null)
                    throw new InvalidDataException("Missing retry records.");
                foreach (var pair in saved)
                {
                    var parts = pair.Key.Split('/');
                    if (parts.Length != 2 || !Guid.TryParse(parts[0], out Guid id) ||
                        !Enum.TryParse(parts[1], out MediaType type) || !Enum.IsDefined(typeof(MediaType), type) ||
                        pair.Value == null || pair.Value.Failures < 1 || pair.Value.NextUtcTicks <= 0 ||
                        pair.Value.NextUtcTicks > DateTime.MaxValue.Ticks)
                        throw new InvalidDataException("Invalid media retry record.");
                    _entries.Add(Key(id, type), pair.Value);
                }
            }
            catch (FileNotFoundException) { /* First run. */ }
            catch (Exception ex)
            {
                Available = false;
                LogManager.GetLogger().Warn(ex, "Cannot read retry times. Leaving retry data unchanged and pausing repair.");
            }
        }

        private static string Key(Guid id, MediaType type) => id + "/" + type;

        internal bool IsRetry(Guid id, MediaType type) => _entries.ContainsKey(Key(id, type));

        internal bool Due(Guid id, MediaType type, DateTime utcNow, bool force)
        {
            return Available && (force || !_entries.TryGetValue(Key(id, type), out var retry)
                || retry.NextUtcTicks <= utcNow.Ticks);
        }

        internal void Clear(Guid id, MediaType type) => _dirty |= _entries.Remove(Key(id, type));

        internal int Miss(Guid id, MediaType type, DateTime utcNow)
        {
            var key = Key(id, type);
            _entries.TryGetValue(key, out var previous);
            var index = Math.Min(Days.Length - 1, Math.Max(0, previous?.Failures ?? 0));
            _entries[key] = new Retry { Failures = index + 1, NextUtcTicks = utcNow.AddDays(Days[index]).Ticks };
            _dirty = true;
            return Days[index];
        }

        internal void Save()
        {
            if (!_dirty || !Available)
                return;
            WriteAtomic(_path, _json.Serialize(_entries));
            _dirty = false;
        }

        internal static void WriteAtomic(string path, string json)
        {
            var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(staging, json);
                if (File.Exists(path))
                    File.Replace(staging, path, null);
                else
                    File.Move(staging, path);
            }
            finally
            {
                if (File.Exists(staging))
                    File.Delete(staging);
            }
        }
    }
}
