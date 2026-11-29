using System;
using System.Collections.Generic;
using System.Linq;
using CerGucuSimulasyonu.Models;

namespace CerGucuSimulasyonu.Services;

public sealed class SimulationRecorder
{
    public const int MaximumDurationSeconds = 7 * 24 * 60 * 60;
    private const int DetailedSamplingDurationSeconds = 60 * 60;
    private const int LongRunSamplingIntervalSeconds = 10;

    private readonly int _maximumDurationSeconds;
    private int _lastRecordedSecond = -1;
    private double _consumedEnergyKwh;
    private double _recoveredEnergyKwh;
    private double _lastTrainConsumedEnergyKwh;
    private double _lastTrainRecoveredEnergyKwh;
    private bool _hasTrainEnergyBaseline;
    private bool _isComplete;

    public SimulationRecorder(int maximumDurationSeconds = MaximumDurationSeconds)
    {
        if (maximumDurationSeconds <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maximumDurationSeconds));
        }

        _maximumDurationSeconds = maximumDurationSeconds;
    }

    public SimulationRunResult? CurrentRun { get; private set; }

    public bool IsComplete => _isComplete;

    public void Start(ScenarioDefinition scenario)
    {
        CurrentRun = new SimulationRunResult
        {
            Scenario = scenario,
            StartedAtUtc = DateTime.UtcNow
        };
        _lastRecordedSecond = -1;
        _consumedEnergyKwh = 0;
        _recoveredEnergyKwh = 0;
        _lastTrainConsumedEnergyKwh = 0;
        _lastTrainRecoveredEnergyKwh = 0;
        _hasTrainEnergyBaseline = false;
        _isComplete = false;
    }

    public bool CaptureIfDue(SimulationData data, double simulationTimeSeconds)
    {
        if (CurrentRun is null)
        {
            throw new InvalidOperationException("Start must be called before capturing simulation data.");
        }
        if (!double.IsFinite(simulationTimeSeconds) || simulationTimeSeconds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(simulationTimeSeconds));
        }

        double trainConsumedEnergyKwh = 0;
        double trainRecoveredEnergyKwh = 0;
        for (int i = 0; i < data.Trenler.Count; i++)
        {
            var t = data.Trenler[i];
            trainConsumedEnergyKwh += t.ToplamTuketilenEnerjiKwh;
            trainRecoveredEnergyKwh += t.ToplamRejeneratifEnerjiKwh;
        }
        if (_hasTrainEnergyBaseline)
        {
            _consumedEnergyKwh += Math.Max(0, trainConsumedEnergyKwh - _lastTrainConsumedEnergyKwh);
            _recoveredEnergyKwh += Math.Max(0, trainRecoveredEnergyKwh - _lastTrainRecoveredEnergyKwh);
        }

        _lastTrainConsumedEnergyKwh = trainConsumedEnergyKwh;
        _lastTrainRecoveredEnergyKwh = trainRecoveredEnergyKwh;
        _hasTrainEnergyBaseline = true;

        int elapsedSecond = (int)Math.Min(
            _maximumDurationSeconds,
            Math.Floor(Math.Max(0, simulationTimeSeconds)));
        _isComplete = simulationTimeSeconds >= _maximumDurationSeconds;
        int second = GetSnapshotSecond(elapsedSecond);
        if (_isComplete)
        {
            second = _maximumDurationSeconds;
        }

        if (second <= _lastRecordedSecond)
        {
            return false;
        }

        CurrentRun.Snapshots.Add(CreateSnapshot(
            data,
            second,
            _consumedEnergyKwh,
            _recoveredEnergyKwh));
        _lastRecordedSecond = second;
        if (_isComplete)
        {
            CurrentRun.CompletedAtUtc = DateTime.UtcNow;
        }

        return true;
    }

    private static int GetSnapshotSecond(int elapsedSecond)
    {
        if (elapsedSecond <= DetailedSamplingDurationSeconds)
        {
            return elapsedSecond;
        }

        return DetailedSamplingDurationSeconds +
               (elapsedSecond - DetailedSamplingDurationSeconds) /
               LongRunSamplingIntervalSeconds *
               LongRunSamplingIntervalSeconds;
    }

    public SimulationRunResult Complete()
    {
        if (CurrentRun is null)
        {
            throw new InvalidOperationException("No simulation run is active.");
        }

        CurrentRun.CompletedAtUtc = DateTime.UtcNow;
        return CurrentRun;
    }

    public void RecordBreakerTrips(IEnumerable<BreakerTripEvent> trips)
    {
        if (CurrentRun is null) return;
        foreach (var trip in trips)
        {
            if (!CurrentRun.BreakerTrips.Any(t => t.SubstationName == trip.SubstationName && t.TimeSecond == trip.TimeSecond))
            {
                CurrentRun.BreakerTrips.Add(trip);
            }
        }
    }

    private static SimulationSnapshot CreateSnapshot(
        SimulationData data,
        int second,
        double consumedEnergyKwh,
        double recoveredEnergyKwh)
    {
        int trainCount = data.Trenler.Count;
        var trains = new TrainSnapshot[trainCount];
        double tractionPower = 0;
        double regenerativePower = 0;
        double netPower = 0;
        double minimumVoltage = double.MaxValue;
        double voltageSum = 0;
        int poweredCount = 0;
        double speedSum = 0;
        int activeCount = 0;

        for (int i = 0; i < trainCount; i++)
        {
            var train = data.Trenler[i];
            string state = $"{train.IsletimDurumu} ({train.Durum})";
            var snap = new TrainSnapshot(
                train.TrenAdi,
                train.HatTipi,
                train.Yon,
                train.Konum,
                train.AnlikHiz,
                train.Ivme,
                train.AnlikMekanikFrenKuvvetiKn,
                train.AnlikPantografGucuKw,
                train.AnlikPantografAkimiA,
                train.KatenerGerilimiV,
                train.CekilenGucKw,
                train.CekilenAkimA,
                train.YolcuSayisi,
                state,
                train.EnYakinTrafo,
                train.IsOutOfSpec,
                train.NeedsLimitReview,
                train.LimitStatus);
            trains[i] = snap;

            if (snap.TractionPowerKw > 0) tractionPower += snap.TractionPowerKw;
            else if (snap.TractionPowerKw < 0) regenerativePower += -snap.TractionPowerKw;

            if (!state.StartsWith("SEFER BEKLİYOR", StringComparison.Ordinal))
            {
                activeCount++;
                speedSum += snap.SpeedKmh;
                if (snap.VoltageV > 0)
                {
                    poweredCount++;
                    netPower += snap.PowerKw;
                    voltageSum += snap.VoltageV;
                    if (snap.VoltageV < minimumVoltage) minimumVoltage = snap.VoltageV;
                }
            }
        }

        int subCount = data.TrafoMerkezleri.Count;
        var substations = new SubstationSnapshot[subCount];
        double maximumRectifierLoad = 0;
        double maximumTransformerLoad = 0;
        bool hasActiveSubstation = false;

        for (int i = 0; i < subCount; i++)
        {
            var substation = data.TrafoMerkezleri[i];
            var snap = new SubstationSnapshot(
                substation.Ad,
                substation.AnlikGucKw,
                substation.AnlikAkimA,
                substation.AnlikGerilimV,
                substation.YuklenmeYuzdesi,
                substation.AnlikDogrultucuGucKw,
                substation.AnlikDogrultucuAkimiA,
                substation.AnlikKopruDogrultucuGucuKw,
                substation.AnlikKopruDogrultucuAkimiA,
                substation.AnlikDcDalgalanmaFrekansiHz,
                substation.AnlikRejeneratifDcGucKw,
                substation.AnlikAcGucKw,
                substation.AnlikAcGorunurGucKva,
                substation.AnlikAcAkimiA,
                substation.TrafoYuklenmeYuzdesi,
                substation.BeslenenTrenSayisi,
                substation.Durum,
                substation.IsOutOfSpec,
                substation.NeedsLimitReview,
                substation.LimitStatus,
                substation.DcKesiciAcik,
                substation.DcKesiciAcmaNedeni);
            substations[i] = snap;

            if (!snap.DcBreakerOpen &&
                snap.State != "DEVRE DIŞI" &&
                snap.State != "DC KESİCİ AÇILDI")
            {
                if (!hasActiveSubstation)
                {
                    hasActiveSubstation = true;
                    maximumRectifierLoad = snap.LoadPercent;
                    maximumTransformerLoad = snap.TransformerLoadPercent;
                }
                else
                {
                    if (snap.LoadPercent > maximumRectifierLoad) maximumRectifierLoad = snap.LoadPercent;
                    if (snap.TransformerLoadPercent > maximumTransformerLoad) maximumTransformerLoad = snap.TransformerLoadPercent;
                }
            }
        }

        int secCount = data.KatenerSeksiyonlari.Count;
        var sections = new SectionSnapshot[secCount];
        for (int i = 0; i < secCount; i++)
        {
            var section = data.KatenerSeksiyonlari[i];
            sections[i] = new SectionSnapshot(
                section.Ad,
                section.HatTipi,
                section.AnlikToplamGucKw,
                section.AnlikToplamAkimA,
                section.OrtalamaGerilimV,
                section.AktifTrenSayisi);
        }

        double minV = poweredCount == 0 ? 0 : minimumVoltage;
        double avgV = poweredCount == 0 ? 0 : voltageSum / poweredCount;
        double avgSpeed = activeCount == 0 ? 0 : speedSum / activeCount;

        return new SimulationSnapshot(
            second,
            tractionPower,
            regenerativePower,
            netPower,
            consumedEnergyKwh,
            recoveredEnergyKwh,
            minV,
            avgV,
            Math.Max(maximumRectifierLoad, maximumTransformerLoad),
            maximumRectifierLoad,
            maximumTransformerLoad,
            avgSpeed,
            trains,
            substations,
            sections);
    }
}
