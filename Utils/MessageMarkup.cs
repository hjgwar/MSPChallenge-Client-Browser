using System.Globalization;
using System.Text.RegularExpressions;

namespace MSPChallenge_Client_Browser.Utils;

/// <summary>A piece of a plan message; <paramref name="Color"/> is a safe "#RRGGBB" value or null.</summary>
public sealed record MessageSegment(string Text, string? Color = null);

/// <summary>
/// The only markup understood in plan messages is Unity's <c>&lt;color=#RRGGBB(AA)&gt;text&lt;/color&gt;</c>.
/// Everything else stays plain text, and segments must always be rendered as text, never as HTML.
/// </summary>
public static partial class MessageMarkup
{
    private const double MaxBrightness = 120;

    [GeneratedRegex("<color=#(?<hex>[0-9a-fA-F]{6})(?:[0-9a-fA-F]{2})?>(?<text>[^<]*)</color>")]
    private static partial Regex ColorTag();

    [GeneratedRegex("^#(?<hex>[0-9a-fA-F]{6})(?:[0-9a-fA-F]{2})?$")]
    private static partial Regex HexColor();

    public static IReadOnlyList<MessageSegment> Parse(string message)
    {
        var segments = new List<MessageSegment>();
        var position = 0;
        foreach (Match match in ColorTag().Matches(message))
        {
            if (match.Index > position)
                segments.Add(new(message[position..match.Index]));
            // The tag's alpha is ignored so that text can't be made invisible.
            segments.Add(new(match.Groups["text"].Value, ReadableOnLight(match.Groups["hex"].Value)));
            position = match.Index + match.Length;
        }

        if (position < message.Length)
            segments.Add(new(message[position..]));
        return segments;
    }

    /// <summary>Wraps text in a color tag as the Unity client does; plain text if the color isn't hex.</summary>
    public static string Colorize(string text, string color)
    {
        var match = HexColor().Match(color);
        if (!match.Success) return text;

        var rgba = color.Length == 9 ? color[1..] : $"{match.Groups["hex"].Value}FF";
        return $"<color=#{rgba.ToUpperInvariant()}>{text}</color>";
    }

    /// <summary>Darkens pale colors (such as yellow), which are unreadable on the light message bubbles.</summary>
    private static string ReadableOnLight(string hex)
    {
        var rgb = Enumerable.Range(0, 3)
            .Select(i => int.Parse(hex.AsSpan(i * 2, 2), NumberStyles.HexNumber))
            .ToArray();
        var brightness = 0.299 * rgb[0] + 0.587 * rgb[1] + 0.114 * rgb[2];
        var factor = brightness > MaxBrightness ? MaxBrightness / brightness : 1;
        return "#" + string.Concat(rgb.Select(channel => ((int)(channel * factor)).ToString("X2")));
    }
}
