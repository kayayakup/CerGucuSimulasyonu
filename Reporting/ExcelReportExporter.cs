using System;
using System.Collections.Generic;
using System.Linq;
using CerGucuSimulasyonu.Models;
using ClosedXML.Excel;

namespace CerGucuSimulasyonu.Reporting;

public sealed class ExcelReportExporter
{
    public void Export(
        string filePath,
        SimulationRunResult result,
        IReadOnlyList<ComplianceResult> complianceResults)
    {
        using var workbook = new XLWorkbook();
        AddSummarySheet(workbook, result);
        AddBreakerTripsSheet(workbook, result);
        AddTimeSeriesSheet(workbook, result);
        AddTrainSheet(workbook, result);
        AddSubstationSheet(workbook, result);
        AddStandardsSheet(workbook, complianceResults);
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
            "Aşılan Koruma Sınırı"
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
            trip.LimitThreshold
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

    private static void AddTrainSheet(XLWorkbook workbook, SimulationRunResult result)
    {
        var sheet = workbook.Worksheets.Add("Trenler");
        sheet.TabColor = XLColor.FromHtml("#2563EB");

        var entries = result.Snapshots.SelectMany(snapshot => snapshot.Trains.Select(train =>
            (Second: snapshot.Second, Train: train))).ToArray();

        var rows = entries.Select(entry => new[]
        {
            entry.Second.ToString(),
            entry.Train.TrainName,
            entry.Train.Line,
            entry.Train.Direction,
            entry.Train.PositionM.ToString("0.0"),
            entry.Train.SpeedKmh.ToString("0.0"),
            entry.Train.AccelerationMps2.ToString("0.00"),
            entry.Train.MechanicalBrakeEffortKn.ToString("0.0"),
            entry.Train.PowerKw.ToString("0.0"),
            Math.Abs(entry.Train.CurrentA) < 0.05 ? "0.0" : entry.Train.CurrentA.ToString("0.0"),
            entry.Train.VoltageV.ToString("0.0"),
            entry.Train.TractionPowerKw.ToString("0.0"),
            Math.Abs(entry.Train.TractionCurrentA) < 0.05 ? "0.0" : entry.Train.TractionCurrentA.ToString("0.0"),
            entry.Train.PassengerCount.ToString(),
            entry.Train.State,
            entry.Train.NearestSubstation,
            entry.Train.LimitStatus
        }).ToArray();

        WriteTable(sheet, 1, 1,
            new[]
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
            },
            rows);

        for (int index = 0; index < entries.Length; index++)
        {
            if (entries[index].Train.IsOutOfSpec)
            {
                sheet.Row(index + 2).Style.Fill.BackgroundColor = XLColor.FromHtml("#FECACA");
                sheet.Row(index + 2).Style.Font.FontColor = XLColor.FromHtml("#7F1D1D");
            }
            else if (entries[index].Train.NeedsLimitReview)
            {
                sheet.Row(index + 2).Style.Fill.BackgroundColor = XLColor.FromHtml("#FEF3C7");
                sheet.Row(index + 2).Style.Font.FontColor = XLColor.FromHtml("#78350F");
            }
        }

        FormatSheet(sheet);
    }

    private static void AddSubstationSheet(XLWorkbook workbook, SimulationRunResult result)
    {
        var sheet = workbook.Worksheets.Add("Trafo_Merkezleri");
        sheet.TabColor = XLColor.FromHtml("#7C3AED");

        var entries = result.Snapshots.SelectMany(snapshot => snapshot.Substations.Select(substation =>
            (Second: snapshot.Second, Substation: substation))).ToArray();

        var rows = entries.Select(entry => new[]
        {
            entry.Second.ToString(),
            entry.Substation.Name,
            entry.Substation.PowerKw.ToString("0.0"),
            Math.Abs(entry.Substation.CurrentA) < 0.05 ? "0.0" : entry.Substation.CurrentA.ToString("0.0"),
            entry.Substation.VoltageV.ToString("0.0"),
            entry.Substation.RectifierPowerKw.ToString("0.0"),
            Math.Abs(entry.Substation.RectifierCurrentA) < 0.05 ? "0.0" : entry.Substation.RectifierCurrentA.ToString("0.0"),
            entry.Substation.BridgeRectifierPowerKw.ToString("0.0"),
            Math.Abs(entry.Substation.BridgeRectifierCurrentA) < 0.05 ? "0.0" : entry.Substation.BridgeRectifierCurrentA.ToString("0.0"),
            entry.Substation.DcRippleFrequencyHz.ToString("0.0"),
            entry.Substation.RegenerativeDcPowerKw.ToString("0.0"),
            entry.Substation.AcInputPowerKw.ToString("0.0"),
            entry.Substation.AcApparentPowerKva.ToString("0.0"),
            Math.Abs(entry.Substation.AcInputCurrentA) < 0.05 ? "0.0" : entry.Substation.AcInputCurrentA.ToString("0.0"),
            entry.Substation.LoadPercent.ToString("0.0"),
            entry.Substation.TransformerLoadPercent.ToString("0.0"),
            entry.Substation.FedTrainCount.ToString(),
            entry.Substation.State,
            entry.Substation.LimitStatus,
            entry.Substation.DcBreakerOpen ? "AÇIK (TRIP)" : "KAPALI (NORMAL)",
            entry.Substation.BreakerTripReason
        }).ToArray();

        WriteTable(sheet, 1, 1,
            new[]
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
            },
            rows);

        for (int index = 0; index < entries.Length; index++)
        {
            if (entries[index].Substation.DcBreakerOpen)
            {
                sheet.Row(index + 2).Style.Fill.BackgroundColor = XLColor.FromHtml("#FEE2E2");
                sheet.Row(index + 2).Style.Font.FontColor = XLColor.FromHtml("#991B1B");
                sheet.Row(index + 2).Style.Font.Bold = true;
            }
            else if (entries[index].Substation.IsOutOfSpec)
            {
                sheet.Row(index + 2).Style.Fill.BackgroundColor = XLColor.FromHtml("#FECACA");
                sheet.Row(index + 2).Style.Font.FontColor = XLColor.FromHtml("#7F1D1D");
            }
            else if (entries[index].Substation.NeedsLimitReview)
            {
                sheet.Row(index + 2).Style.Fill.BackgroundColor = XLColor.FromHtml("#FEF3C7");
                sheet.Row(index + 2).Style.Font.FontColor = XLColor.FromHtml("#78350F");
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
        for (int index = 0; index < headers.Count; index++)
        {
            var cell = sheet.Cell(row, column + index);
            cell.Value = headers[index];
            cell.Style.Font.Bold = true;
            cell.Style.Font.FontSize = 10.5;
            cell.Style.Font.FontColor = XLColor.White;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml(headerBgColor);
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;
            cell.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            cell.Style.Border.OutsideBorderColor = XLColor.FromHtml("#CBD5E1");
        }
        sheet.Row(row).Height = 26;

        for (int rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            var isAlternate = rowIndex % 2 == 1;
            var currentY = row + rowIndex + 1;
            sheet.Row(currentY).Height = 20;

            for (int columnIndex = 0; columnIndex < rows[rowIndex].Length; columnIndex++)
            {
                var cell = sheet.Cell(currentY, column + columnIndex);
                string textVal = rows[rowIndex][columnIndex];
                cell.Value = textVal;
                cell.Style.Font.FontSize = 10;
                cell.Style.Alignment.Vertical = XLAlignmentVerticalValues.Center;

                if (isAlternate)
                {
                    cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#F8FAFC");
                }

                cell.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
                cell.Style.Border.OutsideBorderColor = XLColor.FromHtml("#E2E8F0");
            }
        }

        var lastRow = row + rows.Count;
        var lastColumn = column + headers.Count - 1;
        if (rows.Count > 0)
        {
            sheet.Range(row, column, lastRow, lastColumn).CreateTable();
        }
    }

    private static void FormatSheet(IXLWorksheet sheet)
    {
        sheet.ShowGridLines = true;
        sheet.SheetView.FreezeRows(1);
        sheet.Columns().AdjustToContents();
        foreach (var col in sheet.ColumnsUsed())
        {
            if (col.Width < 12)
            {
                col.Width = 12;
            }
        }
    }
}