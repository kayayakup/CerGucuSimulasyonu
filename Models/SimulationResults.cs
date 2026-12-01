using System;
using System.Collections.Generic;

namespace CerGucuSimulasyonu.Models;

public sealed record TrainSnapshot(
    string TrainName,
    string Line,
    string Direction,
    double PositionM,
    double SpeedKmh,
    double AccelerationMps2,
    double MechanicalBrakeEffortKn,
    double PowerKw,
    double CurrentA,
    double VoltageV,
    double TractionPowerKw,
    double TractionCurrentA,
    int PassengerCount,
    string State,
    string NearestSubstation,
    bool IsOutOfSpec,
    bool NeedsLimitReview,
    string LimitStatus);

public sealed record SubstationSnapshot(
    string Name,
    double PowerKw,
    double CurrentA,
    double VoltageV,
    double LoadPercent,
    double RectifierPowerKw,
    double RectifierCurrentA,
    double BridgeRectifierPowerKw,
    double BridgeRectifierCurrentA,
    double DcRippleFrequencyHz,
    double RegenerativeDcPowerKw,
    double AcInputPowerKw,
    double AcApparentPowerKva,
    double AcInputCurrentA,
    double TransformerLoadPercent,
    int FedTrainCount,
    string State,
    bool IsOutOfSpec,
    bool NeedsLimitReview,
    string LimitStatus,
    bool DcBreakerOpen = false,
    string BreakerTripReason = "");

public sealed record SectionSnapshot(
    string Name,
    string Line,
    double PowerKw,
    double CurrentA,
    double AverageVoltageV,
    int ActiveTrainCount);

public sealed record SimulationSnapshot(
    int Second,
    double TractionPowerKw,
    double RegenerativePowerKw,
    double NetPowerKw,
    double ConsumedEnergyKwh,
    double RecoveredEnergyKwh,
    double MinimumTrainVoltageV,
    double AverageTrainVoltageV,
    double MaximumSubstationLoadPercent,
    double MaximumRectifierLoadPercent,
    double MaximumTransformerLoadPercent,
    double AverageTrainSpeedKmh,
    IReadOnlyList<TrainSnapshot> Trains,
    IReadOnlyList<SubstationSnapshot> Substations,
    IReadOnlyList<SectionSnapshot> Sections);

public sealed record ScenarioDefinition(
    string Id,
    string Name,
    string Description,
    double HeadwaySeconds,
    IReadOnlySet<string> OutOfServiceSubstations);

public sealed record BreakerTripEvent(
    int SequenceNumber,
    int TimeSecond,
    string TimeFormatted,
    string SubstationName,
    double PositionM,
    string StationName,
    string TripReason,
    double CurrentA,
    double VoltageV,
    string LimitThreshold,
    string TrainStatesSummary = "");

public sealed class SimulationRunResult
{
    public required ScenarioDefinition Scenario { get; init; }
    public DateTime StartedAtUtc { get; init; } = DateTime.UtcNow;
    public DateTime CompletedAtUtc { get; set; } = DateTime.UtcNow;
    public int DurationSeconds => Snapshots.Count == 0 ? 0 : Snapshots[^1].Second;
    public List<SimulationSnapshot> Snapshots { get; } = new();
    public List<BreakerTripEvent> BreakerTrips { get; } = new();

    public double MaximumTractionPowerKw => Max(s => s.TractionPowerKw);
    public double MaximumRegenerativePowerKw => Max(s => s.RegenerativePowerKw);
    public double MinimumTrainVoltageV => Min(s => s.MinimumTrainVoltageV);
    public double MaximumSubstationLoadPercent => Max(s => s.MaximumSubstationLoadPercent);
    public double MaximumRectifierLoadPercent => Max(s => s.MaximumRectifierLoadPercent);
    public double MaximumTransformerLoadPercent => Max(s => s.MaximumTransformerLoadPercent);
    public double TotalConsumedEnergyKwh => Snapshots.Count == 0 ? 0 : Snapshots[^1].ConsumedEnergyKwh;
    public double TotalRecoveredEnergyKwh => Snapshots.Count == 0 ? 0 : Snapshots[^1].RecoveredEnergyKwh;

    private double Max(Func<SimulationSnapshot, double> selector) =>
        Snapshots.Count == 0 ? 0 : Snapshots.Max(selector);

    private double Min(Func<SimulationSnapshot, double> selector) =>
        Snapshots.Count == 0 ? 0 : Snapshots.Min(selector);
}

public sealed record StandardReference(
    string Standard,
    string Edition,
    string Clause,
    string Requirement,
    string MeasuredMetric,
    string Limit,
    string Notes,
    string MetricKey = "");

public enum ComplianceStatus
{
    Pass,
    Fail,
    Review
}

public sealed record ComplianceResult(
    StandardReference Reference,
    ComplianceStatus Status,
    string ObservedValue,
    string Comment);
