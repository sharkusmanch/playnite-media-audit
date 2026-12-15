using Playnite.SDK;
using Playnite.SDK.Models;
using System.Globalization;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace MediaAudit
{
    // Invoked only by the background repair worker, one child process at a time.
    internal sealed class TrailerTools
    {
        private static readonly ILogger logger = LogManager.GetLogger();
        private readonly string _ffmpeg;
        private readonly string _probe;
        private readonly string _youtube;
        private readonly CancellationToken _token;
        internal bool Ready => File.Exists(_ffmpeg) && File.Exists(_probe);

        internal TrailerTools(string ffmpeg, string probe, string youtube, CancellationToken token)
        {
            _ffmpeg = ffmpeg;
            _probe = probe;
            _youtube = youtube;
            _token = token;
        }

        private class Paths
        {
            public string FfmpegPath { get; set; }
            public string FfprobePath { get; set; }
            public string YoutubeDlPath { get; set; }
        }

        internal TrailerTools(string dataRoot, CancellationToken token)
        {
            _token = token;
            var config = Path.Combine(dataRoot, "705fdbca-e1fc-4004-b839-1d040b8b4429", "config.json");
            Paths paths = null;
            try
            {
                if (File.Exists(config))
                    paths = new JavaScriptSerializer().Deserialize<Paths>(File.ReadAllText(config));
            }
            catch (Exception ex)
            {
                logger.Warn($"Media repair: cannot read Extra Metadata Loader paths ({ex.GetType().Name}). Checking PATH.");
            }
            _ffmpeg = Resolve(paths?.FfmpegPath, "ffmpeg.exe");
            _probe = Resolve(paths?.FfprobePath, "ffprobe.exe");
            _youtube = Resolve(paths?.YoutubeDlPath, "yt-dlp.exe");
        }

        private static string Resolve(string configured, string name)
        {
            if (!string.IsNullOrWhiteSpace(configured) && Path.IsPathRooted(configured) && File.Exists(configured))
                return configured;
            return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')
                .Where(Path.IsPathRooted).Select(dir => Path.Combine(dir, name)).FirstOrDefault(File.Exists);
        }

        private string Run(string exe, string args, int seconds)
        {
            if (exe == null)
                throw new FileNotFoundException("Configure FFmpeg, FFprobe and yt-dlp in Extra Metadata Loader.");
            _token.ThrowIfCancellationRequested();
            using (var process = new Process())
            {
                process.StartInfo = new ProcessStartInfo(exe, args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    WorkingDirectory = Path.GetTempPath()
                };
                var output = new StringBuilder();
                process.OutputDataReceived += (_, e) => { if (e.Data != null && output.Length < 262144) output.AppendLine(e.Data); };
                process.ErrorDataReceived += (_, e) => { }; // Never log URLs containing signed query strings.
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                var clock = Stopwatch.StartNew();
                while (!process.WaitForExit(200))
                {
                    if (!_token.IsCancellationRequested && clock.Elapsed.TotalSeconds <= seconds)
                        continue;
                    try { process.Kill(); }
                    catch (InvalidOperationException ex) { logger.Debug($"Tool exited during cancellation: {ex.Message}"); }
                    process.WaitForExit(2500);
                    _token.ThrowIfCancellationRequested();
                    throw new TimeoutException($"{Path.GetFileName(exe)} timed out.");
                }
                process.WaitForExit(); // Drain asynchronous output events.
                if (process.ExitCode != 0)
                    throw new InvalidOperationException($"{Path.GetFileName(exe)} failed with exit code {process.ExitCode}.");
                return output.ToString().Trim();
            }
        }

        internal bool FromSteam(string url, string destination)
        {
            if (!Ready)
                return false;
            Run(_ffmpeg, "-nostdin -hide_banner -v error -n -protocol_whitelist https,tls,tcp,crypto " +
                $"-i \"{url}\" -map 0:v:0 -map 0:a:0 -sn -dn -c copy -movflags +faststart \"{destination}\"", 300);
            return Validate(destination);
        }

        private class SearchEntry
        {
            public string id { get; set; }
            public string title { get; set; }
            public string channel { get; set; }
            public string channel_id { get; set; }
            public bool? channel_is_verified { get; set; }
            public double? duration { get; set; }
        }

        internal string YouTubeQuery(Game game)
        {
            if (!Ready || !File.Exists(_youtube) || string.IsNullOrWhiteSpace(game.Name))
                return null;
            if (MediaMatch.Platforms(game).Length == 0 && (MediaMatch.Emulated(game) || !game.ReleaseYear.HasValue))
                return null;
            var query = Regex.Replace(game.Name, @"[^\p{L}\p{Nd} ]", " ").Trim();
            return query.Length < 4 || query.Length > 160 ? null : query;
        }

        internal bool FromYouTube(Game game, string destination)
        {
            var query = YouTubeQuery(game);
            if (query == null)
                return false;
            var name = game.Name;
            var platforms = MediaMatch.Platforms(game);
            var emulated = MediaMatch.Emulated(game);
            const string common = "--ignore-config --quiet --no-playlist --no-progress --encoding utf-8 ";
            var lines = Run(_youtube, common + "--flat-playlist --playlist-end 6 --dump-json " +
                $"\"ytsearch6:{query} official launch trailer\"", 60);
            foreach (var line in lines.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var video = new JavaScriptSerializer().Deserialize<SearchEntry>(line);
                if (video == null || !Regex.IsMatch(video.id ?? "", @"^[a-zA-Z0-9_-]{11}$") ||
                    !video.duration.HasValue || video.duration < 15 || video.duration > 420 ||
                    !MediaMatch.OfficialTrailer(name, video.title, video.channel, video.channel_is_verified == true, video.channel_id))
                    continue;
                if (!MediaMatch.CompatibleRelease(video.title, platforms, game.ReleaseYear, null, emulated))
                {
                    if (!MediaMatch.CompatibleRelease(video.title, platforms, game.ReleaseYear, game.ReleaseYear, emulated))
                        continue;
                    var uploaded = Run(_youtube, common + "--skip-download --print upload_date " +
                        $"https://www.youtube.com/watch?v={video.id}", 60);
                    if (!DateTime.TryParseExact(uploaded, "yyyyMMdd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var date) || date.Year != game.ReleaseYear)
                        continue;
                }
                Run(_youtube, common + "--no-overwrites --no-part --max-filesize 350M " +
                    $"--ffmpeg-location \"{_ffmpeg}\" -f \"bv[vcodec^=avc1][height<=1080]+ba[acodec^=mp4a]/b[ext=mp4][vcodec^=avc1][height<=1080]\" " +
                    $"--merge-output-format mp4 -o \"{destination}\" https://www.youtube.com/watch?v={video.id}", 300);
                return Validate(destination);
            }
            return false;
        }

        private sealed class Probe
        {
            public sealed class Stream
            {
                public string codec_type { get; set; }
                public string codec_name { get; set; }
                public int height { get; set; }
            }
            public sealed class Format { public string duration { get; set; } }
            public Format format { get; set; }
            public Stream[] streams { get; set; }
        }

        internal static bool ValidStreams(string json)
        {
            var info = new JavaScriptSerializer().Deserialize<Probe>(json);
            return info?.streams != null && double.TryParse(info.format?.duration, NumberStyles.Float,
                CultureInfo.InvariantCulture, out var duration) && duration >= 15 && duration <= 420 &&
                info.streams.Any(s => s?.codec_type == "video" && s.codec_name == "h264" && s.height >= 240) &&
                info.streams.Any(s => s?.codec_type == "audio" && s.codec_name == "aac");
        }

        private bool Validate(string path)
        {
            if (!File.Exists(path) || new FileInfo(path).Length == 0)
                return false;
            var data = Run(_probe, "-v error -show_entries stream=codec_type,codec_name,height:format=duration " +
                $"-of json \"{path}\"", 20);
            if (!ValidStreams(data))
                return false;
            Run(_ffmpeg, $"-nostdin -hide_banner -v error -xerror -i \"{path}\" -t 1 -map 0:v:0 -map 0:a:0 -f null -", 30);
            return true;
        }
    }
}
