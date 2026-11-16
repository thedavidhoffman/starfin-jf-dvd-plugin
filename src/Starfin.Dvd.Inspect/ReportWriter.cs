using System.Net;
using System.Text;

namespace Starfin.Dvd;

public static class ReportWriter
{
    public static void Write(DiscManifest disc, string output)
    {
        static string H(string? s) => WebUtility.HtmlEncode(s) ?? "";
        var html = new StringBuilder("""
        <!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width">
        <title>DVD inspection report</title><style>
        body{font:16px system-ui;background:#131921;color:#e8edf3;max-width:1100px;margin:40px auto;padding:0 24px}
        a{color:#8dc6ff}table{border-collapse:collapse;width:100%}td,th{padding:10px;text-align:left;border-bottom:1px solid #3d4958}
        article{padding:24px 0;border-top:1px solid #3d4958}img,video{max-width:100%;width:650px}code{overflow-wrap:anywhere}
        details{margin:16px 0}li{margin:8px 0}.muted{color:#aebccc}
        </style><h1>DVD inspection report</h1>
        <p>Read-only structure and extracted menu previews. This report does not execute DVD navigation.</p>
        """);
        html.Append($"<p>{H(disc.SourceFileName)} · volume {H(disc.VolumeLabel)} · <a href='disc.json'>Raw JSON manifest</a></p>");
        if (disc.ReviewedInterpretation is { } interpretation)
        {
            html.Append("<h2>Reviewed interpretation</h2><p>Disc-specific labels below were reviewed from the extracted artwork. They are separate from automatic parsing.</p>");
            if (interpretation.TryGetProperty("homeMenuAssetId", out var homeId))
            {
                var home = disc.MenuAssets.SingleOrDefault(a => a.Id == homeId.GetString());
                if (home?.Image != null) html.Append($"<p><img src='{H(home.Image)}' alt='Original DVD home menu'></p>");
                if (home?.PreviewVideo != null) html.Append($"<p><video controls preload='none' src='{H(home.PreviewVideo)}' aria-label='Home menu video preview'></video></p>");
            }
            if (interpretation.TryGetProperty("homeOptions", out var options))
            {
                html.Append("<p>Home options: " + string.Join(" · ", options.EnumerateArray().Select(o => H(o.GetProperty("label").GetString()))) + "</p>");
            }
            if (interpretation.TryGetProperty("specialFeatures", out var extras))
            {
                html.Append("<h3>Special features visible in the menus</h3><ul>");
                foreach (var item in extras.EnumerateArray())
                    html.Append($"<li>{H(item.GetProperty("label").GetString())}{(item.TryGetProperty("candidateTitle", out var target) ? $" — candidate title {target.GetInt32()}" : " — menu option")}</li>");
                html.Append("</ul>");
            }
            html.Append($"<details><summary>Show labels, menu options, and candidate playback targets</summary><pre style='white-space:pre-wrap'>{H(interpretation.ToString())}</pre></details>");
        }
        html.Append("<h2>Titles</h2><table><tr><th>Title</th><th>VTS / local title</th><th>Declared duration</th><th>Chapters</th><th>Classification</th></tr>");
        foreach (var t in disc.Titles)
            html.Append($"<tr><td>{t.Number}</td><td>{t.TitleSet} / {t.TitleWithinSet}</td><td>{(t.LinearDurationSeconds is double sec ? TimeSpan.FromSeconds(sec).ToString(@"hh\:mm\:ss") : "Unknown")}</td><td>{t.Chapters.Count}</td><td>{H(t.Classification)}</td></tr>");
        html.Append("</table><h2>Audio and subtitles</h2>");
        foreach (var set in disc.TitleSets)
        {
            html.Append($"<h3>Title set {set.Number}</h3><p>{H(set.Video.Standard)} {H(set.Video.AspectRatio)} · {set.Video.Width} × {set.Video.Height}</p><ul>");
            foreach (var a in set.Audio) html.Append($"<li>Audio {a.Number}: {H(a.Codec)}, {H(a.Language ?? "und")}, {a.Channels} channels, {a.SampleRate} Hz</li>");
            foreach (var s in set.Subtitles) html.Append($"<li>Subpicture {s.Number}: {H(s.Language ?? "und")} (DVD bitmap stream)</li>");
            html.Append("</ul>");
        }
        html.Append("<h2>Menu assets</h2><p>Labels are usually pixels in the artwork. Button rectangles and raw actions are in the manifest; semantic targets are not resolved.</p>");
        foreach (var a in disc.MenuAssets.Where(a => a.Image != null || a.Navigation.Count > 0))
        {
            html.Append($"<article id='{H(a.Id)}'><h3>{H(a.Id)}</h3><p>{a.Seconds:F3}s declared · {H(string.Join(", ", a.UsedBy))}</p>");
            if (a.Image != null) html.Append($"<p><a href='{H(a.Image)}'><img loading='lazy' src='{H(a.Image)}' alt='Extracted DVD menu frame'></a></p>");
            if (a.PreviewVideo != null) html.Append($"<details><summary>Play video sample (up to 12 seconds)</summary><video controls preload='none' src='{H(a.PreviewVideo)}'></video></details>");
            foreach (var n in a.Navigation)
            {
                html.Append("<details><summary>Button geometry and commands</summary><table><tr><th>Group/button</th><th>Rectangle in DVD pixels</th><th>Raw VM command</th></tr>");
                foreach (var b in n.Buttons) html.Append($"<tr><td>{b.Group}/{b.Number}</td><td>{b.X}, {b.Y}, {b.Width} × {b.Height}</td><td><code>{b.CommandHex}</code></td></tr>");
                html.Append("</table></details>");
            }
            foreach (var warning in a.Warnings) html.Append($"<p>{H(warning)}</p>");
            html.Append("</article>");
        }
        html.Append("<h2>Limitations</h2><ul>");
        foreach (var warning in disc.Warnings) html.Append($"<li>{H(warning)}</li>");
        html.Append("</ul></html>");
        File.WriteAllText(Path.Combine(output, "index.html"), html.ToString());
    }
}
