using Playnite.SDK;
using System;
using System.Collections.Generic;
using System.IO;
using System.Web.Script.Serialization;

namespace MediaAudit
{
    // Count attempts by media item. A provider can issue several HTTP requests per item.
    internal sealed class RepairBudget
    {
        internal const int MaxLimit = 10000;
        internal const int MaxMinutes = 7 * 24 * 60;
        private static readonly ILogger logger = LogManager.GetLogger();
        private readonly string _path;
        private readonly int _limit;
        private readonly TimeSpan _window;
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();
        private readonly List<long> _starts = new List<long>();
        internal DateTime? ResumeUtc { get; private set; }
        internal int Deferred { get; private set; }

        internal RepairBudget(string path, int limit, int minutes)
        {
            _path = path;
            _limit = Math.Min(MaxLimit, Math.Max(0, limit));
            _window = TimeSpan.FromMinutes(Math.Min(MaxMinutes, Math.Max(1, minutes)));
            try
            {
                var saved = _json.Deserialize<List<long>>(File.ReadAllText(path));
                if (saved == null || saved.Exists(t => t <= 0 || t > DateTime.MaxValue.AddMinutes(-MaxMinutes).Ticks))
                    throw new InvalidDataException("Invalid repair limit history.");
                _starts = saved;
                _starts.Sort();
            }
            catch (FileNotFoundException) { /* No repair attempts yet. */ }
            catch (Exception ex)
            {
                logger.Warn(ex, "Cannot read Media Audit repair limit history. Pausing downloads for this pass.");
                _limit = 0;
                HistoryUnavailable = true;
            }
        }

        internal bool HistoryUnavailable { get; private set; }

        internal bool TryStart(DateTime now)
        {
            if (_limit == 0 || HistoryUnavailable)
            {
                Deferred++;
                return false;
            }
            // Keep history for the longest supported window, even if the user
            // shortens the interval and then restores it.
            _starts.RemoveAll(t => t <= now.AddMinutes(-MaxMinutes).Ticks);
            if (_starts.Count >= _limit)
            {
                long first = _starts[_starts.Count - _limit];
                if (first > now.Subtract(_window).Ticks)
                {
                    Deferred++;
                    ResumeUtc = new DateTime(first, DateTimeKind.Utc).Add(_window);
                    return false;
                }
            }
            // Keep the window ordered if the clock is adjusted backwards.
            int index = _starts.BinarySearch(now.Ticks);
            _starts.Insert(index < 0 ? ~index : index, now.Ticks);
            if (_starts.Count > MaxLimit)
                _starts.RemoveRange(0, _starts.Count - MaxLimit);
            // Charge before starting so interruption or a restart cannot reset the cap.
            try
            {
                RepairBackoff.WriteAtomic(_path, _json.Serialize(_starts));
            }
            catch (Exception ex)
            {
                logger.Warn(ex, "Cannot save the repair limit history. Pausing downloads for this pass.");
                HistoryUnavailable = true;
                Deferred++;
                return false;
            }
            // A later item can take the slot that opened during this pass.
            // Previously deferred work still needs a wake-up at the next opening.
            if (Deferred > 0)
                ResumeUtc = _starts.Count < _limit ? now :
                    new DateTime(_starts[_starts.Count - _limit], DateTimeKind.Utc).Add(_window);
            return true;
        }
    }
}
