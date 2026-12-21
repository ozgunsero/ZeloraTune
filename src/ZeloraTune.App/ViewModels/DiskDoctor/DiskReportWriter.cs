// Copyright 2026 Sero Yazılım
// SPDX-License-Identifier: Apache-2.0

using System.Globalization;
using System.Text;
using System.Text.Json;
using SkiaSharp;
using ZeloraTune.Core.Localization;
using ZeloraTune.Core.Models;

namespace ZeloraTune.App.ViewModels.DiskDoctor;

/// <summary>Everything a diagnostic report contains.</summary>
public sealed record DiskReport(DoctorDisk Disk, SmartReport? Smart, IReadOnlyList<string> Findings, SurfaceScanResult? Scan, DateTimeOffset Created, BenchmarkResult? Benchmark = null);

/// <summary>
/// The diagnostic report as JSON (machine-readable), HTML (the sector map as colored cells) and PDF (SkiaSharp):
/// disk, verdict, findings, S.M.A.R.T. / NVMe values, the sector map and every unreadable LBA.
/// </summary>
public static class DiskReportWriter
{
    private static readonly string[] Colors = ["#334155", "#10B981", "#FBBF24", "#F97316", "#EF4444", "#00F0FF"];

    private static string ColorOf(SectorState state) => Colors[(int)state];

    public static void WriteJson(Stream stream, DiskReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        using var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
        json.WriteStartObject();
        json.WriteString("generator", "Zelora Tune with AI — Disk Doctor");
        json.WriteString("created", report.Created);

        json.WriteStartObject("disk");
        json.WriteNumber("number", report.Disk.Number);
        json.WriteString("model", report.Disk.Model);
        if (report.Disk.Serial is { } serial)
            json.WriteString("serial", serial);
        json.WriteNumber("sizeBytes", report.Disk.SizeBytes);
        json.WriteString("media", report.Disk.Media.ToString());
        json.WriteString("bus", report.Disk.Bus);
        json.WriteNumber("sectorSize", report.Disk.SectorSize);
        json.WriteStartArray("volumes");
        foreach (var volume in report.Disk.Volumes)
        {
            json.WriteStartObject();
            json.WriteString("root", volume.Root);
            json.WriteString("fileSystem", volume.FileSystem);
            json.WriteNumber("diskOffset", volume.DiskOffset);
            json.WriteNumber("length", volume.Length);
            json.WriteEndObject();
        }

        json.WriteEndArray();
        json.WriteEndObject();

        if (report.Smart is { } smart)
        {
            json.WriteStartObject("health");
            json.WriteString("verdict", smart.Verdict.ToString());
            WriteOptional(json, "temperatureC", smart.TemperatureC);
            WriteOptional(json, "powerOnHours", smart.PowerOnHours);
            WriteOptional(json, "wearPercent", smart.WearPercent);
            json.WriteStartArray("findings");
            foreach (var finding in report.Findings)
                json.WriteStringValue(finding);
            json.WriteEndArray();
            json.WriteStartArray("smart");
            foreach (var a in smart.Attributes)
            {
                json.WriteStartObject();
                json.WriteString("id", a.Id.ToString("X2", CultureInfo.InvariantCulture));
                json.WriteNumber("current", a.Current);
                json.WriteNumber("worst", a.Worst);
                json.WriteNumber("threshold", a.Threshold);
                json.WriteNumber("raw", a.Raw);
                json.WriteString("status", a.Status.ToString());
                json.WriteEndObject();
            }

            json.WriteEndArray();
            if (smart.Nvme is { } nvme)
            {
                json.WriteStartObject("nvme");
                json.WriteNumber("criticalWarning", nvme.CriticalWarning);
                json.WriteNumber("availableSpare", nvme.AvailableSpare);
                json.WriteNumber("availableSpareThreshold", nvme.AvailableSpareThreshold);
                json.WriteNumber("percentageUsed", nvme.PercentageUsed);
                json.WriteNumber("bytesRead", nvme.BytesRead);
                json.WriteNumber("bytesWritten", nvme.BytesWritten);
                json.WriteNumber("powerCycles", nvme.PowerCycles);
                json.WriteNumber("powerOnHours", nvme.PowerOnHours);
                json.WriteNumber("unsafeShutdowns", nvme.UnsafeShutdowns);
                json.WriteNumber("mediaErrors", nvme.MediaErrors);
                json.WriteNumber("errorLogEntries", nvme.ErrorLogEntries);
                json.WriteEndObject();
            }

            json.WriteEndObject();
        }

        if (report.Benchmark is { } bench)
        {
            json.WriteStartObject("speedTest");
            json.WriteString("volume", bench.Volume);
            json.WriteNumber("fileBytes", bench.FileBytes);
            json.WriteNumber("sequentialReadMBps", bench.SequentialReadMBps);
            json.WriteNumber("sequentialWriteMBps", bench.SequentialWriteMBps);
            json.WriteNumber("random4KReadMBps", bench.RandomReadMBps);
            json.WriteNumber("random4KWriteMBps", bench.RandomWriteMBps);
            json.WriteNumber("random4KReadIops", bench.RandomReadIops);
            json.WriteNumber("random4KWriteIops", bench.RandomWriteIops);
            json.WriteEndObject();
        }

        if (report.Scan is { } scan)
        {
            json.WriteStartObject("surfaceScan");
            json.WriteNumber("bytesRead", scan.BytesRead);
            json.WriteNumber("seconds", Math.Round(scan.Elapsed.TotalSeconds, 1));
            json.WriteBoolean("complete", !scan.Cancelled);
            json.WriteStartArray("blocks");
            foreach (var block in scan.Blocks.Where(b => b is not null))
            {
                json.WriteStartObject();
                json.WriteNumber("index", block.Index);
                json.WriteNumber("firstLba", block.FirstLba);
                json.WriteNumber("lbaCount", block.LbaCount);
                json.WriteString("state", block.State.ToString());
                if (block.LatencyMs is { } ms)
                    json.WriteNumber("latencyMs", ms);
                if (block.SpeedMBps is { } speed)
                    json.WriteNumber("speedMBps", speed);
                if (block.BadLbas is { Count: > 0 } bad)
                {
                    json.WriteStartArray("badLbas");
                    foreach (var lba in bad)
                        json.WriteNumberValue(lba);
                    json.WriteEndArray();
                }

                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        json.WriteEndObject();
    }

    private static void WriteOptional(Utf8JsonWriter json, string name, long? value)
    {
        if (value is { } v)
            json.WriteNumber(name, v);
    }

    public static void WriteHtml(Stream stream, DiskReport report, ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(localization);
        // Only the characters HTML gives a meaning; the document is UTF-8, so letters such as "ö" stay readable.
        static string E(string text) => text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal);
        string L(string key) => E(localization[key]);
        var culture = localization.CurrentCulture;
        var html = new StringBuilder();
        html.Append("<!doctype html><html lang=\"").Append(culture.TwoLetterISOLanguageName).Append("\"><head><meta charset=\"utf-8\"><title>")
            .Append(L("Disk.Report.Title")).Append(" — ").Append(E(report.Disk.Model)).Append("</title><style>")
            .Append("body{font-family:Segoe UI,Arial,sans-serif;background:#0f172a;color:#e2e8f0;margin:32px;max-width:1100px}")
            .Append("h1{margin:0 0 4px}h2{margin-top:28px;border-bottom:1px solid #334155;padding-bottom:4px}")
            .Append("table{border-collapse:collapse;width:100%}td,th{padding:6px 8px;border-bottom:1px solid #1e293b;text-align:left}")
            .Append(".muted{color:#94a3b8}.map{display:flex;flex-wrap:wrap;gap:2px}.map i{width:9px;height:9px;border-radius:2px;display:block}")
            .Append(".legend span{display:inline-block;margin-right:16px}.legend i{display:inline-block;width:10px;height:10px;border-radius:2px;margin-right:6px}")
            .Append(".Good{color:#34d399}.Caution{color:#fbbf24}.Bad{color:#f87171}@media print{body{background:#fff;color:#000}}</style></head><body>");

        html.Append("<h1>").Append(L("Disk.Report.Title")).Append("</h1><div class=\"muted\">")
            .Append(E(report.Created.ToString("f", culture))).Append(" · Zelora Tune with AI</div>");

        html.Append("<h2>").Append(E(report.Disk.Model)).Append("</h2><table>");
        Row(L("Disk.Report.Capacity"), E(localization.FormatBytes(report.Disk.SizeBytes)));
        Row(L("Disk.Report.Media"), E($"{localization[$"Disk.Media.{report.Disk.Media}"]} · {report.Disk.Bus}"));
        if (report.Disk.Serial is { } serial)
            Row(L("Disk.Report.Serial"), E(serial));
        Row(L("Disk.Report.Sector"), E(report.Disk.SectorSize.ToString(culture)));
        Row(L("Disk.Report.Volumes"), E(string.Join(", ", report.Disk.Volumes.Select(v => $"{v.Letter} {v.FileSystem}"))));
        html.Append("</table>");

        if (report.Smart is { } smart)
        {
            html.Append("<h2>").Append(L("Disk.Report.Health")).Append(" — <span class=\"").Append(smart.Verdict).Append("\">")
                .Append(L($"Disk.Verdict.{smart.Verdict}")).Append("</span></h2><ul>");
            foreach (var finding in report.Findings)
                html.Append("<li>").Append(E(finding)).Append("</li>");
            html.Append("</ul><table>");
            if (smart.TemperatureC is { } t)
                Row(L("Disk.Report.Temperature"), E(localization.Format("Disk.Temperature", t)));
            if (smart.PowerOnHours is { } hours)
                Row(L("Disk.Value.PowerOn"), E(localization.Format("Disk.Value.Hours", hours)));
            if (smart.Nvme is { } nvme)
            {
                Row(L("Disk.Value.Wear"), E(localization.Format("Disk.Value.Percent", nvme.PercentageUsed)));
                Row(L("Disk.Value.Written"), E(localization.FormatBytes((long)Math.Min(long.MaxValue, nvme.BytesWritten))));
                Row(L("Disk.Value.Spare"), E(localization.Format("Disk.Value.SpareOf", nvme.AvailableSpare, nvme.AvailableSpareThreshold)));
                Row(L("Disk.Value.UnsafeShutdowns"), E(nvme.UnsafeShutdowns.ToString("N0", culture)));
                Row(L("Disk.Value.MediaErrors"), E(nvme.MediaErrors.ToString("N0", culture)));
            }

            html.Append("</table>");
            if (smart.Attributes.Count > 0)
            {
                html.Append("<h2>S.M.A.R.T.</h2><table><tr><th>ID</th><th>").Append(L("Disk.Smart.Column.Name")).Append("</th><th>")
                    .Append(L("Disk.Smart.Column.Current")).Append("</th><th>").Append(L("Disk.Smart.Column.Worst")).Append("</th><th>")
                    .Append(L("Disk.Smart.Column.Threshold")).Append("</th><th>").Append(L("Disk.Smart.Column.Raw")).Append("</th><th>")
                    .Append(L("Disk.Smart.Column.Status")).Append("</th></tr>");
                foreach (var a in smart.Attributes)
                {
                    var id = a.Id.ToString("X2", CultureInfo.InvariantCulture);
                    var name = localization.TryGet($"Disk.Smart.{id}.Name", out var known) ? known : localization.Format("Disk.Smart.Vendor", id);
                    html.Append("<tr><td>").Append(id).Append("</td><td>").Append(E(name)).Append("</td><td>").Append(a.Current).Append("</td><td>")
                        .Append(a.Worst).Append("</td><td>").Append(a.Threshold).Append("</td><td>").Append(a.Raw.ToString("N0", culture))
                        .Append("</td><td>").Append(L($"Disk.SmartStatus.{a.Status}")).Append("</td></tr>");
                }

                html.Append("</table>");
            }
        }

        if (report.Benchmark is { } bench)
        {
            html.Append("<h2>").Append(L("Disk.Benchmark.Title")).Append("</h2><table>");
            Row(L("Disk.Benchmark.SequentialRead"), E(localization.Format("Disk.Speed", bench.SequentialReadMBps)));
            Row(L("Disk.Benchmark.SequentialWrite"), E(localization.Format("Disk.Speed", bench.SequentialWriteMBps)));
            Row(L("Disk.Benchmark.RandomRead"), E(localization.Format("Disk.Benchmark.Random", bench.RandomReadMBps, bench.RandomReadIops)));
            Row(L("Disk.Benchmark.RandomWrite"), E(localization.Format("Disk.Benchmark.Random", bench.RandomWriteMBps, bench.RandomWriteIops)));
            html.Append("</table><p class=\"muted\">").Append(E(localization.Format("Disk.Benchmark.Info", bench.Volume, localization.FormatBytes(bench.FileBytes)))).Append("</p>");
        }

        if (report.Scan is { } scan)
        {
            html.Append("<h2>").Append(L("Disk.Report.SurfaceScan")).Append("</h2><p class=\"legend\">");
            foreach (var state in new[] { SectorState.Optimal, SectorState.Slow, SectorState.Degraded, SectorState.Bad, SectorState.Pending })
                html.Append("<span><i style=\"background:").Append(ColorOf(state)).Append("\"></i>").Append(L($"Disk.Legend.{state}")).Append("</span>");
            html.Append("</p><div class=\"map\">");
            foreach (var block in scan.Blocks)
            {
                var state = block?.State ?? SectorState.Pending;
                html.Append("<i style=\"background:").Append(ColorOf(state)).Append('"');
                if (block is not null)
                    html.Append(" title=\"LBA ").Append(block.FirstLba.ToString(CultureInfo.InvariantCulture)).Append('–').Append(block.LastLba.ToString(CultureInfo.InvariantCulture))
                        .Append(block.LatencyMs is { } ms ? $" · {ms.ToString(CultureInfo.InvariantCulture)} ms" : string.Empty).Append('"');
                html.Append("></i>");
            }

            html.Append("</div>");
            var bad = scan.Blocks.Where(b => b?.BadLbas is { Count: > 0 }).SelectMany(b => b.BadLbas!).ToList();
            if (bad.Count > 0)
                html.Append("<h2>").Append(L("Disk.Report.BadLbas")).Append("</h2><p>").Append(string.Join(", ", bad.Select(l => l.ToString("N0", culture)))).Append("</p>");
        }

        html.Append("</body></html>");
        var bytes = Encoding.UTF8.GetBytes(html.ToString());
        stream.Write(bytes);

        void Row(string label, string value) => html.Append("<tr><th>").Append(label).Append("</th><td>").Append(value).Append("</td></tr>");
    }

    public static void WritePdf(Stream stream, DiskReport report, ILocalizationService localization)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(localization);
        const float PageWidth = 595, PageHeight = 842, Margin = 40;
        var culture = localization.CurrentCulture;
        using var document = SKDocument.CreatePdf(stream);
        using var typeface = SKTypeface.FromFamilyName("Segoe UI") ?? SKTypeface.Default;
        using var bold = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold) ?? typeface;
        using var text = new SKPaint { Color = new SKColor(0x1E, 0x29, 0x3B), IsAntialias = true };
        using var muted = new SKPaint { Color = new SKColor(0x64, 0x74, 0x8B), IsAntialias = true };
        using var body = new SKFont(typeface, 9.5f);
        using var heading = new SKFont(bold, 13);
        using var title = new SKFont(bold, 18);

        SKCanvas canvas = document.BeginPage(PageWidth, PageHeight);
        float y = Margin;

        void NewPageIfNeeded(float needed)
        {
            if (y + needed <= PageHeight - Margin)
                return;
            document.EndPage();
            canvas = document.BeginPage(PageWidth, PageHeight);
            y = Margin;
        }

        void Line(string value, SKFont font, SKPaint paint, float x = Margin, float gap = 4)
        {
            NewPageIfNeeded(font.Size + gap);
            y += font.Size;
            canvas.DrawText(value, x, y, SKTextAlign.Left, font, paint);
            y += gap;
        }

        Line(localization["Disk.Report.Title"], title, text);
        Line($"{report.Created.ToString("f", culture)} · Zelora Tune with AI", body, muted, gap: 12);
        Line(report.Disk.Model, heading, text, gap: 6);
        Line($"{localization["Disk.Report.Capacity"]}: {localization.FormatBytes(report.Disk.SizeBytes)} · {localization[$"Disk.Media.{report.Disk.Media}"]} · {report.Disk.Bus}", body, text);
        Line($"{localization["Disk.Report.Volumes"]}: {string.Join(", ", report.Disk.Volumes.Select(v => $"{v.Letter} {v.FileSystem}"))}", body, text, gap: 12);

        if (report.Smart is { } smart)
        {
            Line($"{localization["Disk.Report.Health"]}: {localization[$"Disk.Verdict.{smart.Verdict}"]}", heading, text, gap: 6);
            foreach (var finding in report.Findings)
                Line("• " + finding, body, text);
            if (smart.TemperatureC is { } t)
                Line($"{localization["Disk.Report.Temperature"]}: {localization.Format("Disk.Temperature", t)}", body, text);
            if (smart.PowerOnHours is { } hours)
                Line($"{localization["Disk.Value.PowerOn"]}: {localization.Format("Disk.Value.Hours", hours)}", body, text);
            if (smart.Nvme is { } nvme)
            {
                Line($"{localization["Disk.Value.Wear"]}: {localization.Format("Disk.Value.Percent", nvme.PercentageUsed)} · {localization["Disk.Value.Written"]}: {localization.FormatBytes((long)Math.Min(long.MaxValue, nvme.BytesWritten))}", body, text);
                Line($"{localization["Disk.Value.UnsafeShutdowns"]}: {nvme.UnsafeShutdowns.ToString("N0", culture)} · {localization["Disk.Value.MediaErrors"]}: {nvme.MediaErrors.ToString("N0", culture)}", body, text);
            }

            y += 8;
            if (smart.Attributes.Count > 0)
            {
                Line("S.M.A.R.T.", heading, text, gap: 6);
                float[] columns = [Margin, Margin + 30, Margin + 250, Margin + 300, Margin + 350, Margin + 405, Margin + 470];
                void Cells(string[] cells, SKFont font, SKPaint paint)
                {
                    NewPageIfNeeded(font.Size + 4);
                    y += font.Size;
                    for (var i = 0; i < cells.Length; i++)
                        canvas.DrawText(cells[i], columns[i], y, SKTextAlign.Left, font, paint);
                    y += 4;
                }

                Cells(["ID", localization["Disk.Smart.Column.Name"], localization["Disk.Smart.Column.Current"], localization["Disk.Smart.Column.Worst"], localization["Disk.Smart.Column.Threshold"], localization["Disk.Smart.Column.Raw"], localization["Disk.Smart.Column.Status"]], body, muted);
                foreach (var a in smart.Attributes)
                {
                    var id = a.Id.ToString("X2", CultureInfo.InvariantCulture);
                    var name = localization.TryGet($"Disk.Smart.{id}.Name", out var known) ? known : localization.Format("Disk.Smart.Vendor", id);
                    if (name.Length > 40)
                        name = name[..39] + "…";
                    Cells([id, name, a.Current.ToString(culture), a.Worst.ToString(culture), a.Threshold.ToString(culture), a.Raw.ToString("N0", culture), localization[$"Disk.SmartStatus.{a.Status}"]], body, text);
                }

                y += 8;
            }
        }

        if (report.Benchmark is { } bench)
        {
            Line(localization["Disk.Benchmark.Title"], heading, text, gap: 6);
            Line($"{localization["Disk.Benchmark.SequentialRead"]}: {localization.Format("Disk.Speed", bench.SequentialReadMBps)} · {localization["Disk.Benchmark.SequentialWrite"]}: {localization.Format("Disk.Speed", bench.SequentialWriteMBps)}", body, text);
            Line($"{localization["Disk.Benchmark.RandomRead"]}: {localization.Format("Disk.Benchmark.Random", bench.RandomReadMBps, bench.RandomReadIops)}", body, text);
            Line($"{localization["Disk.Benchmark.RandomWrite"]}: {localization.Format("Disk.Benchmark.Random", bench.RandomWriteMBps, bench.RandomWriteIops)}", body, text);
            Line(localization.Format("Disk.Benchmark.Info", bench.Volume, localization.FormatBytes(bench.FileBytes)), body, muted, gap: 12);
        }

        if (report.Scan is { } scan && scan.Blocks.Count > 0)
        {
            Line(localization["Disk.Report.SurfaceScan"], heading, text, gap: 8);
            const float Cell = 6, Gap = 1.5f;
            var perRow = (int)((PageWidth - 2 * Margin + Gap) / (Cell + Gap));
            var rows = (scan.Blocks.Count + perRow - 1) / perRow;
            using var fill = new SKPaint { IsAntialias = false };
            for (var row = 0; row < rows; row++)
            {
                NewPageIfNeeded(Cell + Gap);
                for (var column = 0; column < perRow; column++)
                {
                    var index = row * perRow + column;
                    if (index >= scan.Blocks.Count)
                        break;
                    fill.Color = SKColor.Parse(ColorOf(scan.Blocks[index]?.State ?? SectorState.Pending));
                    canvas.DrawRect(Margin + column * (Cell + Gap), y, Cell, Cell, fill);
                }

                y += Cell + Gap;
            }

            y += 6;
            var x = Margin;
            NewPageIfNeeded(14);
            foreach (var state in new[] { SectorState.Optimal, SectorState.Slow, SectorState.Degraded, SectorState.Bad })
            {
                fill.Color = SKColor.Parse(ColorOf(state));
                canvas.DrawRect(x, y + 2, 8, 8, fill);
                var label = localization[$"Disk.Legend.{state}"];
                canvas.DrawText(label, x + 12, y + 10, SKTextAlign.Left, body, text);
                x += 24 + body.MeasureText(label);
            }

            y += 22;
            var bad = scan.Blocks.Where(b => b?.BadLbas is { Count: > 0 }).SelectMany(b => b.BadLbas!).ToList();
            if (bad.Count > 0)
            {
                Line(localization["Disk.Report.BadLbas"], heading, text, gap: 6);
                foreach (var chunk in bad.Chunk(8))
                    Line(string.Join(", ", chunk.Select(l => l.ToString("N0", culture))), body, text);
            }
        }

        document.EndPage();
        document.Close();
    }
}
