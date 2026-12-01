using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using CerGucuSimulasyonu.Models;
using ClosedXML.Excel;

namespace CerGucuSimulasyonu.Reporting;

public sealed class ExcelReportExporter
{
    public void Export(
        string filePath,
        SimulationRunResult result,
        IReadOnlyList<ComplianceResult> complianceResults,
        IProgress<(int Step, int TotalSteps, string Message)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        const int totalSteps = 7;
        using var workbook = new XLWorkbook();

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report((1, totalSteps, "Özet raporu hazırlanıyor..."));
        AddSummarySheet(workbook, result);

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report((2, totalSteps, "DC kesici kayıtları hazırlanıyor..."));
        AddBreakerTripsSheet(workbook, result);

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report((3, totalSteps, "Zaman serisi sayfası yazılıyor..."));
        AddTimeSeriesSheet(workbook, result);

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report((4, totalSteps, "Tren verileri yazılıyor..."));
        AddTrainSheet(workbook, result, cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report((5, totalSteps, "Trafo merkezleri yazılıyor..."));
        AddSubstationSheet(workbook, result, cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report((6, totalSteps, "Standart değerlendirmeleri yazılıyor..."));
        AddStandardsSheet(workbook, complianceResults);

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report((7, totalSteps, "Excel dosyası diske kaydediliyor..."));
        workbook.SaveAs(filePath);
    }

    private static void AddSummarySheet(XLWorkbook workbook, SimulationRunResult result)
    {
        var sheet = workbook.Worksheets.Add("Özet_Rapor");
        sheet.TabColor = XLColor.FromHtml("#1E3A8A");

        sheet.Cell("A1").Value = "CER GÜCÜ SİMÜLASYON RAPORU";
        sheet.Cell("A1").Style.Font.Bold = true;
        sheet.Cell("A1").Style.Font.FontSize = 16;
        sheet.Cell("A1").Style.Font.FontColor = XLColor.FromHtml("#1E3A8A");

        sheet.Cell("A2").Value = "Senaryo:";
        sheet.Cell("A2").Style.Font.Bold = true;
        sheet.Cell("B2").Value = result.Scenario.Name;

        sheet.Cell("A3").Value = "Açıklama:";
        sheet.Cell("A3").Style.Font.Bold = true;
        sheet.Cell("B3").Value = result.Scenario.Description;

        sheet.Cell("A4").Value = "DC Kesici Açma Durumu:";
        sheet.Cell("A4").Style.Font.Bold = true;
        if (result.BreakerTrips.Count > 0)
        {
            sheet.Cell("B4").Value = $"UYARI: {result.BreakerTrips.Count} adet DC kesici koruma açması gerçekleşti!";
            sheet.Cell("B4").Style.Font.Bold = true;
            sheet.Cell("B4").Style.Font.FontColor = XLColor.FromHtml("#DC2626");
        }
        else
        {
            sheet.Cell("B4").Value = "Tüm DC kesiciler kapalı; koruma sınırları aşılmadı (Normal besleme).";
            sheet.Cell("B4").Style.Font.FontColor = XLColor.FromHtml("#16A34A");
        }

        var rows = new[]
        {
            new[] { "Simülasyon Başlangıç Saati", result.StartedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") },
            new[] { "Simülasyon Süresi [s]", result.DurationSeconds.ToString() },
            new[] { "Kayıt Noktası Sayısı", result.Snapshots.Count.ToString() },
            new[] { "Maksimum Cer Gücü [kW]", result.MaximumTractionPowerKw.ToString("0.0") },
            new[] { "Maksimum Rejeneratif Güç [kW]", result.MaximumRegenerativePowerKw.ToString("0.0") },
            new[] { "Minimum Tren Gerilimi [V]", result.MinimumTrainVoltageV.ToString("0.0") },
            new[] { "Maksimum Doğrultucu Yüklenmesi [%]", result.MaximumRectifierLoadPercent.ToString("0.0") },
            new[] { "Maksimum Trafo Yüklenmesi [%]", result.MaximumTransformerLoadPercent.ToString("0.0") },
            new[] { "Pantograf Net Tüketimi [kWh]", result.TotalConsumedEnergyKwh.ToString("0.00") },
            new[] { "Tren Rejeneratif Geri Kazanım [kWh]", result.TotalRecoveredEnergyKwh.ToString("0.00") },
            new[] { "Açılan DC Kesici Sayısı [adet]", result.BreakerTrips.Count.ToString() }
        };

        WriteTable(sheet, 6, 1, new[] { "Performans Metriği", "Sistem Değeri" }, rows);
        FormatSheet(sheet);
    }

    private static void AddBreakerTripsSheet(XLWorkbook workbook, SimulationRunResult result)
    {
        var sheet = workbook.Worksheets.Add("DC_Kesici_Acma_Kayitlari");
        sheet.TabColor = result.BreakerTrips.Count > 0
            ? XLColor.FromHtml("#DC2626")
            : XLColor.FromHtml("#16A34A");

        sheet.Cell("A1").Value = "DC KESİCİ AÇMA VE HAT KORUMA KAYITLARI";
        sheet.Cell("A1").Style.Font.Bold = true;
        sheet.Cell("A1").Style.Font.FontSize = 14;
        sheet.Cell("A1").Style.Font.FontColor = result.BreakerTrips.Count > 0
            ? XLColor.FromHtml("#DC2626")
            : XLColor.FromHtml("#16A34A");

        if (result.BreakerTrips.Count == 0)
        {
            sheet.Cell("A3").Value = "✓ BİLGİ: Bu simülasyon koşusunda hiçbir DC fider kesici açması yaşanmamıştır. Bütün trafo merkezleri belirlenen koruma eşikleri dahilinde kalarak hattı kesintisiz beslemiştir.";
            sheet.Cell("A3").Style.Font.Bold = true;
            sheet.Cell("A3").Style.Font.FontColor = XLColor.FromHtml("#065F46");
            sheet.Range("A3:K3").Row(1).Style.Fill.BackgroundColor = XLColor.FromHtml("#D1FAE5");
            FormatSheet(sheet);
            return;
        }

        var headers = new[]
        {
            "Sıra",
            "Zaman [s]",
            "Simülasyon Saati",
            "Trafo Merkezi (Nerede)",
            "Hat Konumu [m]",
            "Kilometre",
            "İlgili İstasyon",
            "Nasıl / Neden Açıldı (Koruma Türü)",
            "Açma Anındaki Akım [A]",
            "Bara Gerilimi [V]",
            "Aşılan Koruma Sınırı",
            "Tren Konumları ve İşletim Durumları"
        };

        var rows = result.BreakerTrips.Select(trip => new[]
        {
            trip.SequenceNumber.ToString(),
            trip.TimeSecond.ToString(),
            trip.TimeFormatted,
            trip.SubstationName,
            trip.PositionM.ToString("0"),
            $"KM {trip.PositionM / 1000.0:0.000}",
            trip.StationName,
            trip.TripReason,
            trip.CurrentA.ToString("0.0"),
            trip.VoltageV.ToString("0.0"),
            trip.LimitThreshold,
            trip.TrainStatesSummary
        }).ToArray();

        WriteTable(sheet, 3, 1, headers, rows, headerBgColor: "#DC2626");

        for (int i = 0; i < rows.Length; i++)
        {
            var row = sheet.Row(4 + i);
            row.Style.Fill.BackgroundColor = XLColor.FromHtml("#FEE2E2");
            row.Style.Font.FontColor = XLColor.FromHtml("#991B1B");
            row.Style.Font.Bold = true;
        }

        FormatSheet(sheet);
    }

    private static void AddTimeSeriesSheet(XLWorkbook workbook, SimulationRunResult result)
    {
        var sheet = workbook.Worksheets.Add("Zaman_Serisi");
        sheet.TabColor = XLColor.FromHtml("#4F46E5");

        var rows = result.Snapshots.Select(snapshot => new[]
        {
            snapshot.Second.ToString(),
            snapshot.TractionPowerKw.ToString("0.0"),
            snapshot.RegenerativePowerKw.ToString("0.0"),
            snapshot.NetPowerKw.ToString("0.0"),
            snapshot.ConsumedEnergyKwh.ToString("0.000"),
            snapshot.RecoveredEnergyKwh.ToString("0.000"),
            snapshot.MinimumTrainVoltageV.ToString("0.0"),
            snapshot.AverageTrainVoltageV.ToString("0.0"),
            snapshot.MaximumRectifierLoadPercent.ToString("0.0"),
            snapshot.MaximumTransformerLoadPercent.ToString("0.0"),
            snapshot.AverageTrainSpeedKmh.ToString("0.0")
        }).ToArray();

        WriteTable(sheet, 1, 1,
            new[]
            {
                "Saniye",
                "Cer Gücü [kW]",
                "Rejeneratif Güç [kW]",
                "Pantograf Net Güç [kW]",
                "Pantograf Net Tüketim [kWh]",
                "Rejeneratif Geri Kazanım [kWh]",
                "Min. Gerilim [V]",
                "Ortalama Gerilim [V]",
                "Maks. Doğrultucu Yük [%]",
                "Maks. Trafo Yük [%]",
                "Ortalama Tren Hızı [km/h]"
            },
            rows);

        FormatSheet(sheet);
    }

    private static void AddTrainSheet(XLWorkbook workbook, SimulationRunResult result, CancellationToken cancellationToken)
    {
        var sheet = workbook.Worksheets.Add("Trenler");
        sheet.TabColor = XLColor.FromHtml("#2563EB");

        int totalRows = 0;
        for (int i = 0; i < result.Snapshots.Count; i++)
        {
            totalRows += result.Snapshots[i].Trains.Count;
        }

        var rows = new string[totalRows][];
        var highlightIndices = new List<(int RowIndex, bool IsOutOfSpec)>();
        int idx = 0;
        for (int s = 0; s < result.Snapshots.Count; s++)
        {
            if ((s & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var snapshot = result.Snapshots[s];
            string secStr = snapshot.Second.ToString();
            var trains = snapshot.Trains;
            for (int t = 0; t < trains.Count; t++)
            {
                var train = trains[t];
                rows[idx] = new[]
                {
                    secStr,
                    train.TrainName,
                    train.Line,
                    train.Direction,
                    train.PositionM.ToString("0.0"),
                    train.SpeedKmh.ToString("0.0"),
                    train.AccelerationMps2.ToString("0.00"),
                    train.MechanicalBrakeEffortKn.ToString("0.0"),
                    train.PowerKw.ToString("0.0"),
                    Math.Abs(train.CurrentA) < 0.05 ? "0.0" : train.CurrentA.ToString("0.0"),
                    train.VoltageV.ToString("0.0"),
                    train.TractionPowerKw.ToString("0.0"),
                    Math.Abs(train.TractionCurrentA) < 0.05 ? "0.0" : train.TractionCurrentA.ToString("0.0"),
                    train.PassengerCount.ToString(),
                    train.State,
                    train.NearestSubstation,
                    train.LimitStatus
                };

                if (train.IsOutOfSpec)
                {
                    highlightIndices.Add((idx, true));
                }
                else if (train.NeedsLimitReview)
                {
                    highlightIndices.Add((idx, false));
                }

                idx++;
            }
        }

        var headers = new[]
        {
            "Saniye",
            "Tren Adı",
            "Hat",
            "Yön",
            "Konum [m]",
            "Hız [km/h]",
            "İvme [m/s²]",
            "Mekanik Fren [kN]",
            "Pantograf Gücü [kW]",
            "Pantograf Akımı [A]",
            "Katener Gerilimi [V]",
            "Motor Gücü [kW]",
            "Motor Akımı [A]",
            "Yolcu Sayısı",
            "İşletim Durumu",
            "En Yakın TM",
            "Standart Limit Durumu"
        };

        WriteTable(sheet, 1, 1, headers, rows);

        int colCount = headers.Length;
        foreach (var (rowIndex, isOutOfSpec) in highlightIndices)
        {
            var rowRange = sheet.Range(rowIndex + 2, 1, rowIndex + 2, colCount);
            if (isOutOfSpec)
            {
                rowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#FECACA");
                rowRange.Style.Font.FontColor = XLColor.FromHtml("#7F1D1D");
            }
            else
            {
                rowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#FEF3C7");
                rowRange.Style.Font.FontColor = XLColor.FromHtml("#78350F");
            }
        }

        FormatSheet(sheet);
    }

    private static void AddSubstationSheet(XLWorkbook workbook, SimulationRunResult result, CancellationToken cancellationToken)
    {
        var sheet = workbook.Worksheets.Add("Trafo_Merkezleri");
        sheet.TabColor = XLColor.FromHtml("#7C3AED");

        int totalRows = 0;
        for (int i = 0; i < result.Snapshots.Count; i++)
        {
            totalRows += result.Snapshots[i].Substations.Count;
        }

        var rows = new string[totalRows][];
        var highlightIndices = new List<(int RowIndex, byte Severity)>();
        int idx = 0;
        for (int s = 0; s < result.Snapshots.Count; s++)
        {
            if ((s & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
            var snapshot = result.Snapshots[s];
            string secStr = snapshot.Second.ToString();
            var substations = snapshot.Substations;
            for (int t = 0; t < substations.Count; t++)
            {
                var substation = substations[t];
                rows[idx] = new[]
                {
                    secStr,
                    substation.Name,
                    substation.PowerKw.ToString("0.0"),
                    Math.Abs(substation.CurrentA) < 0.05 ? "0.0" : substation.CurrentA.ToString("0.0"),
                    substation.VoltageV.ToString("0.0"),
                    substation.RectifierPowerKw.ToString("0.0"),
                    Math.Abs(substation.RectifierCurrentA) < 0.05 ? "0.0" : substation.RectifierCurrentA.ToString("0.0"),
                    substation.BridgeRectifierPowerKw.ToString("0.0"),
                    Math.Abs(substation.BridgeRectifierCurrentA) < 0.05 ? "0.0" : substation.BridgeRectifierCurrentA.ToString("0.0"),
                    substation.DcRippleFrequencyHz.ToString("0.0"),
                    substation.RegenerativeDcPowerKw.ToString("0.0"),
                    substation.AcInputPowerKw.ToString("0.0"),
                    substation.AcApparentPowerKva.ToString("0.0"),
                    Math.Abs(substation.AcInputCurrentA) < 0.05 ? "0.0" : substation.AcInputCurrentA.ToString("0.0"),
                    substation.LoadPercent.ToString("0.0"),
                    substation.TransformerLoadPercent.ToString("0.0"),
                    substation.FedTrainCount.ToString(),
                    substation.State,
                    substation.LimitStatus,
                    substation.DcBreakerOpen ? "AÇIK (TRIP)" : "KAPALI (NORMAL)",
                    substation.BreakerTripReason
                };

                if (substation.DcBreakerOpen)
                {
                    highlightIndices.Add((idx, 3));
                }
                else if (substation.IsOutOfSpec)
                {
                    highlightIndices.Add((idx, 2));
                }
                else if (substation.NeedsLimitReview)
                {
                    highlightIndices.Add((idx, 1));
                }

                idx++;
            }
        }

        var headers = new[]
        {
            "Saniye",
            "Trafo Merkezi",
            "Net DC Güç [kW]",
            "Net DC Akım [A]",
            "DC Bara Gerilimi [V]",
            "Doğrultucu DC Güç [kW]",
            "Doğrultucu DC Akım [A]",
            "Köprü Başı Güç [kW]",
            "Köprü Başı Akım [A]",
            "12-Pulse Ripple [Hz]",
            "Rejeneratif DC Güç [kW]",
            "AC Giriş Gücü [kW]",
            "AC Görünür Güç [kVA]",
            "AC Giriş Akımı [A]",
            "Doğrultucu Yükü [%]",
            "Trafo Yükü [%]",
            "Beslenen Tren",
            "İşletme Durumu",
            "Güvenlik Durumu",
            "DC Kesici Durumu",
            "Kesici Açma Nedeni"
        };

        WriteTable(sheet, 1, 1, headers, rows);

        int colCount = headers.Length;
        foreach (var (rowIndex, severity) in highlightIndices)
        {
            var rowRange = sheet.Range(rowIndex + 2, 1, rowIndex + 2, colCount);
            if (severity == 3)
            {
                rowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#FEE2E2");
                rowRange.Style.Font.FontColor = XLColor.FromHtml("#991B1B");
                rowRange.Style.Font.Bold = true;
            }
            else if (severity == 2)
            {
                rowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#FECACA");
                rowRange.Style.Font.FontColor = XLColor.FromHtml("#7F1D1D");
            }
            else
            {
                rowRange.Style.Fill.BackgroundColor = XLColor.FromHtml("#FEF3C7");
                rowRange.Style.Font.FontColor = XLColor.FromHtml("#78350F");
            }
        }

        FormatSheet(sheet);
    }

    private static void AddStandardsSheet(XLWorkbook workbook, IReadOnlyList<ComplianceResult> results)
    {
        var sheet = workbook.Worksheets.Add("Standartlar");
        sheet.TabColor = XLColor.FromHtml("#0D9488");

        var rows = results.Select(result => new[]
        {
            result.Reference.Standard,
            result.Reference.Edition,
            result.Reference.Clause,
            result.Reference.Requirement,
            result.Reference.MeasuredMetric,
            result.Reference.Limit,
            result.Status.ToString().ToUpperInvariant(),
            result.ObservedValue,
            result.Comment,
            result.Reference.Notes
        }).ToArray();

        WriteTable(sheet, 1, 1,
            new[]
            {
                "Standart",
                "Baskı / Yıl",
                "Madde",
                "Gereksinim",
                "Ölçülen Metrik",
                "Kabul Limiti",
                "Uygunluk Durumu",
                "Simülasyonda Gözlenen",
                "Mühendislik Değerlendirmesi",
                "Teknik Not"
            },
            rows);

        for (int i = 0; i < results.Count; i++)
        {
            if (results[i].Status == ComplianceStatus.Fail)
            {
                sheet.Row(i + 2).Style.Fill.BackgroundColor = XLColor.FromHtml("#FEE2E2");
                sheet.Row(i + 2).Style.Font.FontColor = XLColor.FromHtml("#991B1B");
            }
            else if (results[i].Status == ComplianceStatus.Review)
            {
                sheet.Row(i + 2).Style.Fill.BackgroundColor = XLColor.FromHtml("#FEF3C7");
                sheet.Row(i + 2).Style.Font.FontColor = XLColor.FromHtml("#78350F");
            }
            else
            {
                sheet.Row(i + 2).Style.Fill.BackgroundColor = XLColor.FromHtml("#ECFDF5");
                sheet.Row(i + 2).Style.Font.FontColor = XLColor.FromHtml("#065F46");
            }
        }

        FormatSheet(sheet);
    }

    private static void WriteTable(
        IXLWorksheet sheet,
        int row,
        int column,
        IReadOnlyList<string> headers,
        IReadOnlyList<string[]> rows,
        string headerBgColor = "#1E3A8A")
    {
        sheet.RowHeight = 20;
        int lastColumn = column + headers.Count - 1;

        for (int index = 0; index < headers.Count; index++)
        {
            sheet.Cell(row, column + index).Value = headers[index];
        }

        var headerRange = sheet.Range(row, column, row, lastColumn);
        headerRange.Style.Font.Bold = true;
        headerRange.Style.Font.FontSize = 10.5;
        headerRange.Style.Font.FontColor = XLColor.White;
        headerRange.Style.Fill.BackgroundColor = XLColor.FromHtml(headerBgColor);
        headerRange.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        headerRange.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
        headerRange.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        headerRange.Style.Border.OutsideBorderColor = XLColor.FromHtml("#CBD5E1");
        sheet.Row(row).Height = 26;

        if (rows.Count > 0)
        {
            sheet.Cell(row + 1, column).InsertData(rows);

            int lastRow = row + rows.Count;
            var dataRange = sheet.Range(row + 1, column, lastRow, lastColumn);
            dataRange.Style.Font.FontSize = 10;
            dataRange.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

            var table = sheet.Range(row, column, lastRow, lastColumn).CreateTable();
            table.Theme = XLTableTheme.TableStyleLight9;
            table.ShowRowStripes = true;
        }
    }

    private static void FormatSheet(IXLWorksheet sheet)
    {
        sheet.ShowGridLines = true;
        sheet.SheetView.FreezeRows(1);
        sheet.Columns().AdjustToContents(1, 200);
        foreach (var col in sheet.ColumnsUsed())
        {
            if (col.Width < 12)
            {
                col.Width = 12;
            }
        }
    }
}