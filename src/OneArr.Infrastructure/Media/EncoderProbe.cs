using System.Globalization;
using System.Text.RegularExpressions;

namespace OneArr.Infrastructure.Media;

/// <summary>One encoder OneArr knows how to drive. Kind is video or audio; Hardware marks the
/// GPU encoders, which are only usable when the matching hardware and driver actually work —
/// being listed by `ffmpeg -encoders` proves nothing, which is what the test encode is for.</summary>
public sealed record KnownEncoder(string Name, string Codec, string Kind, bool Hardware, string Label);

/// <summary>
/// Encoder capability facts: which encoders this ffmpeg build lists, how to ask each one for a
/// given quality, how to test-encode with it, and how to read ffmpeg's progress output. Pure
/// parsing/argument building, so fixture output covers it in tests without a real ffmpeg.
/// </summary>
public static class EncoderProbe
{
    /// <summary>Encoders the re-encoder can use, best-first within each codec: hardware before
    /// software, because auto preference picks the first tested-usable hardware encoder and
    /// falls back to software. Audio encoders and copy are reported for completeness; the
    /// encode path copies audio/subtitles rather than re-encoding them.</summary>
    public static readonly IReadOnlyList<KnownEncoder> Known =
    [
        new("hevc_nvenc", "hevc", "video", true, "HEVC · NVIDIA NVENC"),
        new("hevc_qsv", "hevc", "video", true, "HEVC · Intel Quick Sync"),
        new("hevc_amf", "hevc", "video", true, "HEVC · AMD AMF"),
        new("libx265", "hevc", "video", false, "HEVC · libx265 (software)"),
        new("av1_nvenc", "av1", "video", true, "AV1 · NVIDIA NVENC"),
        new("av1_qsv", "av1", "video", true, "AV1 · Intel Quick Sync"),
        new("av1_amf", "av1", "video", true, "AV1 · AMD AMF"),
        new("libsvtav1", "av1", "video", false, "AV1 · SVT-AV1 (software)"),
        new("aac", "aac", "audio", false, "AAC audio"),
        new("libopus", "opus", "audio", false, "Opus audio"),
        new("copy", "copy", "copy", false, "Stream copy (no re-encode)"),
    ];

    public static KnownEncoder? Find(string name) =>
        Known.FirstOrDefault(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Parses `ffmpeg -encoders` output into the set of encoder names it lists. Lines
    /// look like " V....D libx265  libx265 H.265 / HEVC (codec hevc)"; the header and legend
    /// lines are skipped by requiring the six-character flag column.</summary>
    public static IReadOnlySet<string> ParseEncoders(string output)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            // " V....D libx265 ..." — flag column is [VAS][.FSXBD]{5} after one space.
            var match = Regex.Match(line, @"^\s[VAS][.FSXBD]{5}\s+(\S+)\s");
            if (match.Success) names.Add(match.Groups[1].Value);
        }
        return names;
    }

    /// <summary>Parses `ffmpeg -hwaccels` output (one method per line after the header).</summary>
    public static IReadOnlyList<string> ParseHwaccels(string output) =>
        output.Split('\n').Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith("Hardware acceleration", StringComparison.OrdinalIgnoreCase))
            .ToList();

    /// <summary>Quality arguments for one encoder. The rule's quality number is CRF for software
    /// encoders and the equivalent constant-quality value for hardware (NVENC -cq, QSV
    /// -global_quality, AMF QP): lower is better quality and bigger files, 18–24 is the sane
    /// range for library re-encodes, 20 is the default.</summary>
    public static IReadOnlyList<string> QualityArgs(string encoder, int quality) => encoder switch
    {
        "libx265" => ["-crf", Num(quality), "-preset", "medium"],
        "libsvtav1" => ["-crf", Num(quality), "-preset", "6"],
        "hevc_nvenc" or "av1_nvenc" => ["-rc", "vbr", "-cq", Num(quality), "-b:v", "0", "-preset", "p5"],
        "hevc_qsv" or "av1_qsv" => ["-global_quality", Num(quality), "-preset", "medium"],
        "hevc_amf" or "av1_amf" => ["-rc", "cqp", "-qp_i", Num(quality), "-qp_p", Num(quality), "-quality", "quality"],
        _ => ["-crf", Num(quality)],
    };

    /// <summary>
    /// A tiny synthetic encode proving an encoder actually works on this machine: three seconds
    /// of generated test pattern (or a sine tone for audio encoders) to a temp file. A listed
    /// NVENC encoder on a machine with no NVIDIA GPU fails here and is reported not usable
    /// instead of being assumed. Copy needs no test and is never passed here.
    /// </summary>
    public static IReadOnlyList<string> TestEncodeArgs(KnownEncoder encoder, string outputPath)
    {
        if (encoder.Kind == "audio")
            return ["-hide_banner", "-nostdin", "-y",
                "-f", "lavfi", "-i", "sine=frequency=440:duration=3",
                "-c:a", encoder.Name, outputPath];
        return ["-hide_banner", "-nostdin", "-y",
            "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=30:duration=3",
            "-c:v", encoder.Name, .. QualityArgs(encoder.Name, 23),
            "-pix_fmt", "yuv420p", outputPath];
    }

    /// <summary>Seconds of synthetic media a test encode produces; speed is this over wall time
    /// when ffmpeg does not report its own speed figure.</summary>
    public const double TestEncodeSeconds = 3.0;

    private static readonly Regex SpeedPattern = new(@"speed=\s*([0-9]+(?:\.[0-9]+)?)x", RegexOptions.Compiled);

    /// <summary>The last `speed=1.23x` figure in ffmpeg output, or null when none was reported.</summary>
    public static double? ParseSpeed(string output)
    {
        double? speed = null;
        foreach (Match match in SpeedPattern.Matches(output))
            if (double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                speed = value;
        return speed;
    }

    private static string Num(int value) => value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// Incremental parser for `ffmpeg -progress pipe:1` output: key=value lines in blocks ending
/// with progress=continue|end. Feed lines as they arrive; read the latest encoded position and
/// speed. Pure and stateful only in the latest values, so fixture lines cover it in tests.
/// </summary>
public sealed class FfmpegProgressParser
{
    /// <summary>Encoded position in seconds (out_time_us / out_time_ms), null until reported.
    /// Note out_time_ms is historically microseconds despite the name; both are treated as such.</summary>
    public double? PositionSeconds { get; private set; }
    /// <summary>Encode speed as a multiple of realtime (speed=2.5x), null until reported.</summary>
    public double? Speed { get; private set; }
    public bool Ended { get; private set; }

    public void Feed(string line)
    {
        var eq = line.IndexOf('=');
        if (eq <= 0) return;
        var key = line[..eq].Trim();
        var value = line[(eq + 1)..].Trim();
        switch (key)
        {
            case "out_time_us":
            case "out_time_ms":
                if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var micros) && micros >= 0)
                    PositionSeconds = micros / 1_000_000.0;
                break;
            case "out_time":
                // "00:01:23.456789"
                if (TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var span))
                    PositionSeconds = span.TotalSeconds;
                break;
            case "speed":
                var trimmed = value.TrimEnd('x');
                if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var speed) && speed > 0)
                    Speed = speed;
                break;
            case "progress":
                if (value == "end") Ended = true;
                break;
        }
    }

    /// <summary>Progress percent against the source duration, clamped to 0–100. Null when the
    /// position or duration is unknown — the UI shows no number rather than a made-up one.</summary>
    public double? Percent(double? durationSeconds)
    {
        if (PositionSeconds is not double position || durationSeconds is not double duration || duration <= 0)
            return null;
        return Math.Clamp(position / duration * 100.0, 0, 100);
    }

    /// <summary>ETA in seconds from remaining media over reported speed. Null when either is unknown.</summary>
    public long? EtaSeconds(double? durationSeconds)
    {
        if (PositionSeconds is not double position || Speed is not double speed || speed <= 0
            || durationSeconds is not double duration)
            return null;
        var remaining = Math.Max(0, duration - position);
        return (long)Math.Ceiling(remaining / speed);
    }
}
