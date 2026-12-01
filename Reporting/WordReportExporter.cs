using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using CerGucuSimulasyonu.Models;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace CerGucuSimulasyonu.Reporting;

public sealed class WordReportExporter
{
    private sealed class TrainLimitAggregate
    {
        public string Name { get; }
        public int FirstSecond { get; set; }
        public int LastSecond { get; set; }
        public double MinVoltage { get; set; } = double.MaxValue;
        public double MaxVoltage { get; set; } = double.MinValue;
        public double MaxSpeed { get; set; }
        public HashSet<string> Statuses { get; } = new(StringComparer.Ordinal);

        public TrainLimitAggregate(string name, int firstSecond)
        {
            Name = name;
            FirstSecond = firstSecond;
            LastSecond = firstSecond;
        }

        public void Add(int second, TrainSnapshot train)
        {
            if (second < FirstSecond) FirstSecond = second;
            if (second > LastSecond) LastSecond = second;
            if (train.VoltageV < MinVoltage) MinVoltage = train.VoltageV;
            if (train.VoltageV > MaxVoltage) MaxVoltage = train.VoltageV;
            if (train.SpeedKmh > MaxSpeed) MaxSpeed = train.SpeedKmh;
            if (!string.IsNullOrWhiteSpace(train.LimitStatus)) Statuses.Add(train.LimitStatus);
        }

        public string[] ToRow() => new[]
        {
            Name,
            FirstSecond.ToString(),
            LastSecond.ToString(),
            string.Join(", ", Statuses),
            MinVoltage.ToString("0.0"),
            MaxVoltage.ToString("0.0"),
            MaxSpeed.ToString("0.0")
        };
    }

    private sealed class SubstationLimitAggregate
    {
        public string Name { get; }
        public int FirstSecond { get; set; }
        public int LastSecond { get; set; }
        public double MaxLoad { get; set; }
        public double MaxPower { get; set; } = double.MinValue;
        public double MinVoltage { get; set; } = double.MaxValue;
        public HashSet<string> Statuses { get; } = new(StringComparer.Ordinal);

        public SubstationLimitAggregate(string name, int firstSecond)
        {
            Name = name;
            FirstSecond = firstSecond;
            LastSecond = firstSecond;
        }

        public void Add(int second, SubstationSnapshot sub)
        {
            if (second < FirstSecond) FirstSecond = second;
            if (second > LastSecond) LastSecond = second;
            double load = Math.Max(sub.LoadPercent, sub.TransformerLoadPercent);
            if (load > MaxLoad) MaxLoad = load;
            if (sub.PowerKw > MaxPower) MaxPower = sub.PowerKw;
            if (sub.VoltageV < MinVoltage) MinVoltage = sub.VoltageV;
            if (!string.IsNullOrWhiteSpace(sub.LimitStatus)) Statuses.Add(sub.LimitStatus);
        }

        public string[] ToOutOfSpecRow() => new[]
        {
            Name,
            FirstSecond.ToString(),
            LastSecond.ToString(),
            string.Join(", ", Statuses),
            MaxLoad.ToString("0.0"),
            MaxPower.ToString("0.0"),
            MinVoltage.ToString("0.0")
        };

        public string[] ToReviewRow() => new[]
        {
            Name,
            FirstSecond.ToString(),
            LastSecond.ToString(),
            string.Join(", ", Statuses),
            MaxLoad.ToString("0.0")
        };
    }

    public void Export(
        string filePath,
        SimulationRunResult result,
        IReadOnlyList<ComplianceResult> complianceResults,
        IProgress<(int Step, int TotalSteps, string Message)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        const int totalSteps = 5;
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report((1, totalSteps, "Word belgesi oluşturuluyor..."));

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filePath))!);
        using var document = WordprocessingDocument.Create(
            filePath,
            WordprocessingDocumentType.Document);

        var mainPart = document.AddMainDocumentPart();
        mainPart.Document = new Document(new Body());
        var body = mainPart.Document.Body!;

        // Rapor Başlığı & Üst Bilgiler
        AddParagraph(body, "DEMİRYOLU CER GÜCÜ SİMÜLASYON RAPORU", "Title", fontSizePt: 22, bold: true, colorHex: "1E3A8A");
        AddParagraph(body, $"Senaryo Analizi: {result.Scenario.Name}", "Heading1", fontSizePt: 15, bold: true, colorHex: "1E40AF");
        AddParagraph(body, result.Scenario.Description, fontSizePt: 10.5, italic: true, colorHex: "475569");
        AddParagraph(body, $"Toplam Simülasyon Süresi: {result.DurationSeconds} s | Kayıt Noktası: {result.Snapshots.Count} adet | Analiz Tarihi: {DateTime.Now:dd.MM.yyyy HH:mm}", fontSizePt: 9.5, colorHex: "64748B");
        AddParagraph(body, $"Simülasyon Başlangıç Saati: {result.StartedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}", fontSizePt: 9.5, colorHex: "64748B");

        // 1. DC KESİCİ AÇMA VE HAT KORUMA KAYITLARI (Öncelikli Bölüm)
        AddParagraph(body, "1. DC Kesici Açma ve Hat Koruma Kayıtları", "Heading1", fontSizePt: 14, bold: true, colorHex: "1E3A8A");
        if (result.BreakerTrips.Count == 0)
        {
            AddCalloutParagraph(body,
                "✓ GÜVENLİ İŞLETİM: Bu simülasyon koşusunda hiçbir DC fider kesici açması kaydedilmemiştir. Bütün trafo merkezleri belirlenen termik, yüksek akım, kısa devre ve düşük gerilim sınırları dahilinde kalarak hattı kesintisiz ve dengeli biçimde beslemiştir.",
                fillColor: "D1FAE5", textColor: "065F46", borderColor: "10B981");
        }
        else
        {
            AddCalloutParagraph(body,
                $"⚠️ DİKKAT (KESİCİ TRİP): Simülasyon süresince toplam {result.BreakerTrips.Count} adet DC kesici açma olayı tespit edilmiştir! İlgili trafo merkezleri belirlenen elektriksel koruma sınırlarına ulaştığında fider kesicilerini açarak devreden çıkmış, hat yükü otomatik olarak hattın diğer aktif trafolarına aktarılmıştır.",
                fillColor: "FEE2E2", textColor: "991B1B", borderColor: "DC2626");

            var tripHeaders = new[]
            {
                "No",
                "Zaman",
                "Trafo (Nerede)",
                "Konum / İstasyon",
                "Nasıl / Neden Açıldı (Koruma Türü)",
                "Açma Akımı [A]",
                "Bara Gerilimi [V]",
                "Aşılan Sınır",
                "Tren Konumları ve İşletim Durumları"
            };

            var tripRows = result.BreakerTrips.Select(trip => new[]
            {
                trip.SequenceNumber.ToString(),
                $"{trip.TimeSecond} s ({trip.TimeFormatted})",
                trip.SubstationName,
                $"{trip.PositionM:0} m (KM {trip.PositionM / 1000.0:0.000}) - {trip.StationName}",
                trip.TripReason,
                $"{trip.CurrentA:0.0} A",
                $"{trip.VoltageV:0.0} V",
                trip.LimitThreshold,
                trip.TrainStatesSummary
            }).ToArray();

            AddTable(body, tripHeaders, tripRows, headerBgColor: "DC2626", highlightRows: true);
        }

        // 2. ANA SİSTEM SONUÇLARI
        AddParagraph(body, "2. Ana Sistem Sonuçları", "Heading1", fontSizePt: 14, bold: true, colorHex: "1E3A8A");
        AddTable(body,
            new[] { "Performans ve Güç Metriği", "Sistem Analiz Değeri" },
            new[]
            {
                new[] { "Maksimum Çekilen Cer Gücü", $"{result.MaximumTractionPowerKw:0.0} kW" },
                new[] { "Maksimum Rejeneratif Geri Kazanım Gücü", $"{result.MaximumRegenerativePowerKw:0.0} kW" },
                new[] { "Minimum Tren Pantograf Gerilimi", $"{result.MinimumTrainVoltageV:0.0} V" },
                new[] { "Maksimum Doğrultucu Yüklenme Oranı", $"{result.MaximumRectifierLoadPercent:0.0} %" },
                new[] { "Maksimum Cer Trafosu Yüklenme Oranı", $"{result.MaximumTransformerLoadPercent:0.0} %" },
                new[] { "Pantograf Net Enerji Tüketimi", $"{result.TotalConsumedEnergyKwh:0.00} kWh" },
                new[] { "Tren Rejeneratif Üretimi (Geri Kazanılan)", $"{result.TotalRecoveredEnergyKwh:0.00} kWh" },
                new[] { "Açılan DC Fider Kesici Sayısı", $"{result.BreakerTrips.Count} adet" }
            });

        // 3. STANDART REFERANSLARI VE UYGUNLUK
        AddParagraph(body, "3. Standart Referansları ve Uygunluk Değerlendirmesi", "Heading1", fontSizePt: 14, bold: true, colorHex: "1E3A8A");
        AddTable(body,
            new[] { "Standart", "Baskı", "Madde", "Gereksinim / Limit", "Uygunluk", "Mühendislik Açıklaması" },
            complianceResults.Select(item => new[]
            {
                item.Reference.Standard,
                item.Reference.Edition,
                item.Reference.Clause,
                $"{item.Reference.Requirement} ({item.Reference.Limit})",
                item.Status.ToString().ToUpperInvariant(),
                item.Comment
            }).ToArray());

        // 4. ZAMAN SERİSİ ÖZETİ
        AddParagraph(body, "4. Zaman Serisi Özeti (60 Saniyelik Örnekler)", "Heading1", fontSizePt: 14, bold: true, colorHex: "1E3A8A");
        AddTable(body,
            new[] { "Saniye", "Cer Gücü [kW]", "Rejen. Güç [kW]", "Min. Gerilim [V]", "Maks. Doğrultucu Yük [%]", "Maks. Trafo Yük [%]" },
            result.Snapshots
                .Where(snapshot => snapshot.Second % 60 == 0 || snapshot == result.Snapshots[^1])
                .Select(snapshot => new[]
                {
                    snapshot.Second.ToString(),
                    $"{snapshot.TractionPowerKw:0.0}",
                    $"{snapshot.RegenerativePowerKw:0.0}",
                    $"{snapshot.MinimumTrainVoltageV:0.0}",
                    $"{snapshot.MaximumRectifierLoadPercent:0.0}",
                    $"{snapshot.MaximumTransformerLoadPercent:0.0}"
                }).ToArray());

        // 5. TRAFO MERKEZLERİ ELEKTRİKSEL ÖZETİ
        AddParagraph(body, "5. Trafo Merkezleri Elektriksel Durum Özeti (Son Kayıt)", "Heading1", fontSizePt: 14, bold: true, colorHex: "1E3A8A");
        SimulationSnapshot? finalSnapshot = result.Snapshots.LastOrDefault();
        AddTable(body,
            new[]
            {
                "TM", "Net DC P [kW]", "Doğrultucu P [kW]", "Köprü Başı P [kW]",
                "Köprü Başı I [A]", "DC Ripple [Hz]", "Rejen. DC [kW]",
                "AC P [kW]", "AC S [kVA]", "AC I [A]", "Doğrultucu Yük [%]", "Trafo Yük [%]"
            },
            finalSnapshot?.Substations.Select(substation => new[]
            {
                substation.Name,
                $"{substation.PowerKw:0.0}",
                $"{substation.RectifierPowerKw:0.0}",
                $"{substation.BridgeRectifierPowerKw:0.0}",
                $"{substation.BridgeRectifierCurrentA:0.0}",
                $"{substation.DcRippleFrequencyHz:0.0}",
                $"{substation.RegenerativeDcPowerKw:0.0}",
                $"{substation.AcInputPowerKw:0.0}",
                $"{substation.AcApparentPowerKva:0.0}",
                $"{substation.AcInputCurrentA:0.0}",
                $"{substation.LoadPercent:0.0}",
                $"{substation.TransformerLoadPercent:0.0}"
            }).ToArray() ?? Array.Empty<string[]>());

        // Tek geçişte limit dışı / inceleme gerektiren tren ve trafoları topla
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report((3, totalSteps, "Limit ve standart ihlalleri taranıyor..."));
        var trainOutMap = new Dictionary<string, TrainLimitAggregate>(StringComparer.Ordinal);
        var trainReviewMap = new Dictionary<string, TrainLimitAggregate>(StringComparer.Ordinal);
        var subOutMap = new Dictionary<string, SubstationLimitAggregate>(StringComparer.Ordinal);
        var subReviewMap = new Dictionary<string, SubstationLimitAggregate>(StringComparer.Ordinal);

        for (int s = 0; s < result.Snapshots.Count; s++)
        {
            if ((s & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var snapshot = result.Snapshots[s];
            int sec = snapshot.Second;

            var trains = snapshot.Trains;
            for (int t = 0; t < trains.Count; t++)
            {
                var train = trains[t];
                if (train.IsOutOfSpec)
                {
                    if (!trainOutMap.TryGetValue(train.TrainName, out var agg))
                    {
                        agg = new TrainLimitAggregate(train.TrainName, sec);
                        trainOutMap[train.TrainName] = agg;
                    }
                    agg.Add(sec, train);
                }
                else if (train.NeedsLimitReview)
                {
                    if (!trainReviewMap.TryGetValue(train.TrainName, out var agg))
                    {
                        agg = new TrainLimitAggregate(train.TrainName, sec);
                        trainReviewMap[train.TrainName] = agg;
                    }
                    agg.Add(sec, train);
                }
            }

            var subs = snapshot.Substations;
            for (int t = 0; t < subs.Count; t++)
            {
                var sub = subs[t];
                if (sub.IsOutOfSpec)
                {
                    if (!subOutMap.TryGetValue(sub.Name, out var agg))
                    {
                        agg = new SubstationLimitAggregate(sub.Name, sec);
                        subOutMap[sub.Name] = agg;
                    }
                    agg.Add(sec, sub);
                }
                else if (sub.NeedsLimitReview)
                {
                    if (!subReviewMap.TryGetValue(sub.Name, out var agg))
                    {
                        agg = new SubstationLimitAggregate(sub.Name, sec);
                        subReviewMap[sub.Name] = agg;
                    }
                    agg.Add(sec, sub);
                }
            }
        }

        progress?.Report((4, totalSteps, "Rapor tabloları oluşturuluyor..."));

        // 6. LİMİT DIŞI VE İNCELEME GEREKTİREN TRENLER
        AddParagraph(body, "6. Limit Dışı Trenler", "Heading1", fontSizePt: 14, bold: true, colorHex: "1E3A8A");
        var trainLimitRows = trainOutMap.Values.Select(a => a.ToRow()).ToArray();

        if (trainLimitRows.Length == 0)
        {
            AddParagraph(body, "✓ Simülasyon boyunca limit dışına çıkan tren kaydedilmedi (Bütün gerilimler EN 50163 limitleri dahilindedir).", fontSizePt: 10, colorHex: "059669");
        }
        else
        {
            AddHighlightedTable(body,
                new[] { "Tren", "İlk Saniye", "Son Saniye", "Limit Durumu", "Min. Gerilim [V]", "Maks. Gerilim [V]", "Maks. Hız [km/h]" },
                trainLimitRows,
                "FECACA",
                "7F1D1D");
        }

        // 7. İNCELEME GEREKTİREN TRENLER
        AddParagraph(body, "7. İnceleme Gerektiren Trenler", "Heading1", fontSizePt: 14, bold: true, colorHex: "1E3A8A");
        var trainReviewRows = trainReviewMap.Values.Select(a => a.ToRow()).ToArray();

        if (trainReviewRows.Length > 0)
        {
            AddHighlightedTable(body,
                new[] { "Tren", "İlk Saniye", "Son Saniye", "İnceleme Durumu", "Min. Gerilim [V]", "Maks. Gerilim [V]", "Maks. Hız [km/h]" },
                trainReviewRows,
                "FEF3C7",
                "78350F");
        }
        else
        {
            AddParagraph(body, "✓ Ek inceleme gerektiren tren kaydedilmedi.", fontSizePt: 10, colorHex: "059669");
        }

        // 8. LİMİT / DUTY İNCELEMESİ GEREKTİREN TRAFOLAR
        AddParagraph(body, "8. Limit / Duty İncelemesi Gerektiren Trafolar", "Heading1", fontSizePt: 14, bold: true, colorHex: "1E3A8A");
        var substationLimitRows = subOutMap.Values.Select(a => a.ToOutOfSpecRow()).ToArray();

        if (substationLimitRows.Length == 0)
        {
            AddParagraph(body, "✓ Simülasyon boyunca nominal limit dışına çıkan trafo kaydedilmedi.", fontSizePt: 10, colorHex: "059669");
        }
        else
        {
            AddHighlightedTable(body,
                new[] { "Trafo", "İlk Saniye", "Son Saniye", "Limit Durumu", "Maks. Yük [%]", "Maks. Güç [kW]", "Min. Gerilim [V]" },
                substationLimitRows,
                "FECACA",
                "7F1D1D");
        }

        var substationReviewRows = subReviewMap.Values.Select(a => a.ToReviewRow()).ToArray();

        if (substationReviewRows.Length > 0)
        {
            AddHighlightedTable(body,
                new[] { "Trafo", "İlk Saniye", "Son Saniye", "İnceleme Durumu", "Maks. Yük [%]" },
                substationReviewRows,
                "FEF3C7",
                "78350F");
        }
        else
        {
            AddParagraph(body, "✓ Duty/RMS aşırı yük incelemesi gerektiren trafo merkezi kaydedilmedi.", fontSizePt: 10, colorHex: "059669");
        }

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report((5, totalSteps, "Word dosyası diske kaydediliyor..."));
        mainPart.Document.Save();
    }

    private static void AddParagraph(
        Body body,
        string text,
        string? style = null,
        double fontSizePt = 10.5,
        bool bold = false,
        bool italic = false,
        string? colorHex = null)
    {
        var paragraph = new Paragraph();
        var paragraphProperties = new ParagraphProperties();
        if (!string.IsNullOrWhiteSpace(style))
        {
            paragraphProperties.ParagraphStyleId = new ParagraphStyleId { Val = style };
        }
        paragraphProperties.SpacingBetweenLines = new SpacingBetweenLines { After = "120", Before = "40" };
        paragraph.ParagraphProperties = paragraphProperties;

        var run = new Run();
        var runProperties = new RunProperties();
        runProperties.FontSize = new FontSize { Val = ((int)(fontSizePt * 2)).ToString() };
        if (bold) runProperties.Bold = new Bold();
        if (italic) runProperties.Italic = new Italic();
        if (!string.IsNullOrWhiteSpace(colorHex)) runProperties.Color = new Color { Val = colorHex };
        runProperties.RunFonts = new RunFonts { Ascii = "Calibri", HighAnsi = "Calibri" };

        run.RunProperties = runProperties;
        run.Append(new Text(text));
        paragraph.Append(run);
        body.Append(paragraph);
    }

    private static void AddCalloutParagraph(
        Body body,
        string text,
        string fillColor = "F1F5F9",
        string textColor = "1E293B",
        string borderColor = "3B82F6")
    {
        var table = new Table(new TableProperties(
            new TableWidth { Type = TableWidthUnitValues.Pct, Width = "5000" },
            new TableBorders(
                new LeftBorder { Val = BorderValues.Single, Size = 24, Color = borderColor },
                new TopBorder { Val = BorderValues.None },
                new RightBorder { Val = BorderValues.None },
                new BottomBorder { Val = BorderValues.None },
                new InsideHorizontalBorder { Val = BorderValues.None },
                new InsideVerticalBorder { Val = BorderValues.None })));

        var row = new TableRow();
        var cell = new TableCell();
        cell.TableCellProperties = new TableCellProperties(
            new Shading { Val = ShadingPatternValues.Clear, Fill = fillColor },
            new TableCellMargin(
                new TopMargin { Width = "140", Type = TableWidthUnitValues.Dxa },
                new BottomMargin { Width = "140", Type = TableWidthUnitValues.Dxa },
                new LeftMargin { Width = "200", Type = TableWidthUnitValues.Dxa },
                new RightMargin { Width = "200", Type = TableWidthUnitValues.Dxa }));

        var p = new Paragraph();
        var run = new Run();
        var rPr = new RunProperties(
            new FontSize { Val = "21" },
            new Color { Val = textColor },
            new Bold(),
            new RunFonts { Ascii = "Calibri", HighAnsi = "Calibri" });
        run.RunProperties = rPr;
        run.Append(new Text(text));
        p.Append(run);
        cell.Append(p);
        row.Append(cell);
        table.Append(row);
        body.Append(table);

        var spacer = new Paragraph(new ParagraphProperties(new SpacingBetweenLines { After = "120" }));
        body.Append(spacer);
    }

    private static void AddTable(
        Body body,
        IReadOnlyList<string> headers,
        IReadOnlyList<string[]> rows,
        string headerBgColor = "1E3A8A",
        bool highlightRows = false)
    {
        var table = new Table(new TableProperties(
            new TableWidth { Type = TableWidthUnitValues.Pct, Width = "5000" },
            new TableBorders(
                new TopBorder { Val = BorderValues.Single, Size = 6, Color = "CBD5E1" },
                new BottomBorder { Val = BorderValues.Single, Size = 6, Color = "CBD5E1" },
                new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4, Color = "E2E8F0" },
                new InsideVerticalBorder { Val = BorderValues.Single, Size = 4, Color = "E2E8F0" },
                new LeftBorder { Val = BorderValues.Single, Size = 6, Color = "CBD5E1" },
                new RightBorder { Val = BorderValues.Single, Size = 6, Color = "CBD5E1" })));

        table.Append(CreateRow(headers, isHeader: true, headerFill: headerBgColor));

        for (int i = 0; i < rows.Count; i++)
        {
            string? fill = highlightRows
                ? "FEE2E2"
                : (i % 2 == 1 ? "F8FAFC" : "FFFFFF");
            string? fontColor = highlightRows ? "991B1B" : "0F172A";
            table.Append(CreateRow(rows[i], isHeader: false, fill: fill, fontColor: fontColor));
        }

        body.Append(table);
        var spacer = new Paragraph(new ParagraphProperties(new SpacingBetweenLines { After = "160" }));
        body.Append(spacer);
    }

    private static void AddHighlightedTable(
        Body body,
        IReadOnlyList<string> headers,
        IReadOnlyList<string[]> rows,
        string fill,
        string fontColor)
    {
        var table = new Table(new TableProperties(
            new TableWidth { Type = TableWidthUnitValues.Pct, Width = "5000" },
            new TableBorders(
                new TopBorder { Val = BorderValues.Single, Size = 6, Color = "CBD5E1" },
                new BottomBorder { Val = BorderValues.Single, Size = 6, Color = "CBD5E1" },
                new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4, Color = "E2E8F0" },
                new InsideVerticalBorder { Val = BorderValues.Single, Size = 4, Color = "E2E8F0" },
                new LeftBorder { Val = BorderValues.Single, Size = 6, Color = "CBD5E1" },
                new RightBorder { Val = BorderValues.Single, Size = 6, Color = "CBD5E1" })));

        table.Append(CreateRow(headers, isHeader: true, headerFill: "1E3A8A"));
        foreach (var row in rows)
        {
            table.Append(CreateRow(row, isHeader: false, fill: fill, fontColor: fontColor));
        }

        body.Append(table);
        var spacer = new Paragraph(new ParagraphProperties(new SpacingBetweenLines { After = "160" }));
        body.Append(spacer);
    }

    private static TableRow CreateRow(
        IReadOnlyList<string> cells,
        bool isHeader,
        string? fill = null,
        string? fontColor = null,
        string headerFill = "1E3A8A")
    {
        var row = new TableRow();
        foreach (var cellText in cells)
        {
            var run = new Run(new Text(cellText));
            var properties = new RunProperties(
                new RunFonts { Ascii = "Calibri", HighAnsi = "Calibri" },
                new FontSize { Val = isHeader ? "21" : "19" });

            if (isHeader)
            {
                properties.Bold = new Bold();
                properties.Color = new Color { Val = "FFFFFF" };
            }
            else if (fontColor is not null)
            {
                properties.Color = new Color { Val = fontColor };
            }

            run.RunProperties = properties;

            var paragraph = new Paragraph(run);
            paragraph.ParagraphProperties = new ParagraphProperties(
                new SpacingBetweenLines { After = "0", Before = "0" },
                new Justification { Val = isHeader ? JustificationValues.Center : JustificationValues.Left });

            var tableCell = new TableCell(paragraph);
            var cellProperties = new TableCellProperties(
                new TableCellMargin(
                    new TopMargin { Width = "90", Type = TableWidthUnitValues.Dxa },
                    new BottomMargin { Width = "90", Type = TableWidthUnitValues.Dxa },
                    new LeftMargin { Width = "120", Type = TableWidthUnitValues.Dxa },
                    new RightMargin { Width = "120", Type = TableWidthUnitValues.Dxa }),
                new TableCellVerticalAlignment { Val = TableVerticalAlignmentValues.Center });

            if (isHeader)
            {
                cellProperties.Shading = new Shading { Val = ShadingPatternValues.Clear, Fill = headerFill };
            }
            else if (fill is not null)
            {
                cellProperties.Shading = new Shading { Val = ShadingPatternValues.Clear, Fill = fill };
            }

            tableCell.TableCellProperties = cellProperties;
            row.Append(tableCell);
        }
        return row;
    }
}