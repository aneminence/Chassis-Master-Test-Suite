using System.Text.Json;
using Chassis_Master_Test_Suite.Analysis;
using Chassis_Master_Test_Suite.Communication.GSpot;
using Chassis_Master_Test_Suite.Core;
using Chassis_Master_Test_Suite.Recorder;

namespace ChassisMasterTestSuite.Tests;

public class GateValidityTests
{
    [Fact]
    public void KmlGap_CannotSupplyCrossingsButNextPairCan()
    {
        var xml = new System.Text.StringBuilder("<kml xmlns:gx='http://www.google.com/kml/ext/2.2'><gx:Track>");
        for (int i = 0; i < 5; i++)
        {
            xml.Append($"<when>2026-01-01T00:00:0{i}Z</when>");
            xml.Append(i == 2 ? "<gx:coord/>" :
                FormattableString.Invariant($"<gx:coord>121 {Lat(i * 10):R} 0</gx:coord>"));
        }
        xml.Append("<Data name='GxTrackExtendedData'><value>10,1;10,1;10,1;10,1;10,1</value></Data></gx:Track></kml>");
        var raw = KmlTrackImporter.ToVehicleSamples(KmlTrackImporter.ImportXml(xml.ToString()));
        var rows = SlopeEnricher.EnrichAll(SampleEnricher.EnrichAll(raw));
        Assert.Empty(GateRunEngine.Compute(rows, Gate(11), Gate(29)));
        Assert.Empty(GateRunEngine.Compute(rows, Gate(5), Gate(35)));
        Assert.True(Check(rows, 35, ChannelIds.Velocity, from: 31, to: 39).Pass);
    }

    [Fact]
    public void Gap_RestartsScanInBatchAndLive()
    {
        var rows = new[] { Row(0, 0), Row(1, 10), Row(10, 0), Row(11, 10), Row(12, 30) };
        var start = Gate(5);
        var end = Gate(25);
        var batch = GateRunEngine.Compute(rows, start, end);
        var run = Assert.Single(batch);
        Assert.True(run.Pass);
        Assert.Equal(3, run.StartSampleIndex);
        var scan = new LiveRunScan();
        var live = new List<TestRunResult>();
        for (int i = 2; i <= rows.Length; i++)
            live.AddRange(GateRunEngine.Compute(rows[..i], start, end, null, null, null, null, scan));
        Assert.Equal(JsonSerializer.Serialize(batch), JsonSerializer.Serialize(live));
    }

    private static double Lat(double m) => 31 + m / 111320;
    private static GateDefinition Gate(double m) =>
        new() { Name = $"G{m}", Latitude = Lat(m), Longitude = 121, HeadingDeg = 0 };
    private static VehicleSample Row(int i, double x, double? sensor = 0, string? vehicle = null)
    {
        var channels = new Dictionary<string, double> { [ChannelIds.Velocity] = 36 };
        if (sensor.HasValue) channels["sensor"] = sensor.Value;
        return new VehicleSample { Timestamp = i * 1000, SpeedKph = 36, Latitude = Lat(x),
            Longitude = 121, VehicleId = vehicle, Channels = channels };
    }

    private static VehicleSample[] Track() => [Row(0, 0), Row(1, 10), Row(2, 20), Row(3, 30)];

    private static TestRunResult Check(IReadOnlyList<VehicleSample> samples, double m,
        string channel = "sensor", double min = -1, double max = 40, double from = 11, double to = 29)
    {
        var at = Gate(m);
        var rule = new GatePassCondition { AtGateId = at.Id, ChannelId = channel, Min = min, Max = max };
        return Assert.Single(GateRunEngine.Compute(samples, Gate(from), Gate(to), [rule], _ => at));
    }

    [Fact]
    public void GateCsv_DoesNotExportPlaceholderVelocityThresholds()
    {
        var csv = TestResultsCsvExporter.BuildCsv([Check(Track(), 15)], TestDefinition.Gate());
        Assert.DoesNotContain("velocity@0", csv);
        Assert.Contains("# TestType=Gate EntryMin_kph=unset EntryMax_kph=unset", csv);
    }

    [Theory]
    [InlineData(0d, 36.001, "0", "36.001")]
    [InlineData(null, 40d, "unset", "40")]
    [InlineData(30d, null, "30", "unset")]
    public void GateCsv_ExportsTheEntryBoundsUsedByCompute(double? min, double? max, string lower, string upper)
    {
        var definition = TestDefinition.Gate(min, max);
        var runs = GateRunEngine.Compute(Track(), Gate(11), Gate(29), definition.GateEntryMinKph, definition.GateEntryMaxKph);
        Assert.True(Assert.Single(runs).Pass);
        Assert.Contains($"# TestType=Gate EntryMin_kph={lower} EntryMax_kph={upper}",
            TestResultsCsvExporter.BuildCsv(runs, definition));
    }

    [Fact]
    public void LegacyGateSession_DoesNotInventAnEntrySpeedLimit()
    {
        var settings = JsonSerializer.Deserialize<TestResultsSettingsDto>("""{"Type":"Gate"}""")!;
        Assert.Equal("", settings.StartThreshold);
        Assert.Equal("", settings.EndThreshold);
        Assert.Equal("100", new TestResultsSettingsDto().EndThreshold);
    }

    [Theory]
    [InlineData("", "", true, true)]
    [InlineData("", "36", true, true)]
    [InlineData("36", "", true, true)]
    [InlineData("70", "80", true, false)]
    [InlineData("80", "70", false, false)]
    [InlineData("NaN", "80", false, false)]
    [InlineData("36", "Infinity", false, false)]
    [InlineData("bad", "", false, false)]
    public void OptionalEntryBounds_RejectInvalidAndFilterRuns(string lower, string upper, bool valid, bool expected)
    {
        Assert.Equal(valid, GatePassCondition.TryEntrySpeeds(lower, upper, out var min, out var max, out var error));
        Assert.Equal(valid, string.IsNullOrEmpty(error));
        if (!valid) return;
        Assert.Equal(lower == "", min is null);
        Assert.Equal(upper == "", max is null);
        Assert.Equal(expected, GateRunEngine.Compute(Track(), Gate(11), Gate(29), min, max).Count == 1);
    }

    [Theory]
    [InlineData(5, false)]
    [InlineData(10.996, false)]
    [InlineData(11, true)]
    [InlineData(11.004, true)]
    [InlineData(29, true)]
    [InlineData(29.004, false)]
    public void FractionalWindow_IncludesOnlyActualCrossings(double position, bool expected)
    {
        var run = Check(Track(), position);
        Assert.Equal(1100, run.StartTimestampMs);
        Assert.Equal(2900, run.EndTimestampMs);
        Assert.Equal(expected, run.Pass);
        if (!expected) Assert.Contains("window", run.FailReason);
    }

    [Theory]
    [InlineData(null, 0d)]
    [InlineData(0d, null)]
    [InlineData(null, null)]
    [InlineData(double.NaN, 10d)]
    [InlineData(10d, double.PositiveInfinity)]
    public void MissingEitherSide_IsNotZero(double? a, double? b)
    {
        var run = Check([Row(0, 0), Row(1, 10, a), Row(2, 20, b), Row(3, 30)], 15);
        Assert.False(run.Pass);
        Assert.Null(Assert.Single(run.PassMeasurements).Value);
        Assert.Contains("sensor", run.FailReason);
        Assert.Contains("Fail,", TestResultsCsvExporter.BuildCsv([run], TestDefinition.Gate()));
    }

    [Fact]
    public void FirstInWindow_IsAuthoritative_NotFirstEverOrFirstPassing()
    {
        var samples = new[] { Row(0, 0, 99), Row(1, 10, 99), Row(2, 20), Row(3, 0), Row(4, 10, 99), Row(5, 30) };
        var run = Check(samples, 5);
        Assert.True(run.Pass);
        Assert.Equal(0.0, Assert.Single(run.PassMeasurements).Value);
        samples[2] = Row(2, 20, null);
        Assert.False(Check(samples, 5).Pass);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(5, true)]
    [InlineData(9, false)]
    public void SameSegment_IsOrderedAndBounded(double m, bool expected)
    {
        var run = Check([Row(0, 0), Row(1, 10)], m, from: 2, to: 8);
        Assert.Equal(expected, run.Pass);
        Assert.Equal(.6, run.DurationSeconds, 6);
        Assert.Equal(6, run.DistanceMeters, 5);
    }

    [Fact]
    public void InvalidBounds_CannotPassEvenIfEngineCalledDirectly()
    {
        Assert.False(Check(Track(), 15, min: double.NegativeInfinity).Pass);
        Assert.False(Check(Track(), 15, max: double.PositiveInfinity).Pass);
        Assert.False(Check(Track(), 15, min: 20, max: 1).Pass);
    }

    [Fact]
    public void GateContinuity_RejectsMixedSourcesBackwardsAndLongGap()
    {
        foreach (var third in new[] { Row(2, 20, vehicle: "B"), Row(0, 20), Row(8, 20) })
        {
            var rows = new[] { Row(0, 0), Row(1, 10), third, Row(9, 30) };
            Assert.DoesNotContain(GateRunEngine.Compute(rows, Gate(5), Gate(25)), r => r.Pass);
        }
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("bad", false)]
    [InlineData("NaN", false)]
    [InlineData("0", true)]
    public void VboReader_OnlyRecordedLongaccCanPass(string cell, bool expected)
    {
        var path = Path.GetTempFileName();
        try
        {
            var rows = Enumerable.Range(0, 4).Select(i =>
                FormattableString.Invariant($"00000{i}.000 {Lat(i * 10) * 60:R} -7260 36 {cell}"));
            File.WriteAllText(path, "[column names]\ntime lat long velocity" +
                (cell == "" ? "" : " Longacc") + "\n[data]\n" + string.Join("\n", rows));
            var data = SampleEnricher.EnrichAll(new VboReader(path).ReadAll());
            Assert.Equal(expected, Check(data, 15, ChannelIds.Longacc).Pass);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(ChannelIds.Heading)]
    [InlineData(ChannelIds.Height)]
    [InlineData(ChannelIds.Longacc)]
    [InlineData(ChannelIds.Latacc)]
    [InlineData(ChannelIds.ZAccel)]
    [InlineData(ChannelIds.YawRate)]
    [InlineData(ChannelIds.Velocity)]
    [InlineData(ChannelIds.SlopePct)]
    public void KmlMissingDoesNotQualify(string channel)
    {
        var points = Enumerable.Range(0, 4).Select(i => new KmlTrackPoint
            { Latitude = Lat(i * 10), Longitude = 121, TimeUtc = DateTimeOffset.UnixEpoch.AddSeconds(i) }).ToArray();
        var raw = KmlTrackImporter.ToVehicleSamples(new KmlTrack { Name = "T", Points = points });
        Assert.False(Check(SlopeEnricher.EnrichAll(SampleEnricher.EnrichAll(raw)), 15, channel).Pass);
    }

    [Theory]
    [InlineData("missing * 2", false)]
    [InlineData("invalid/", false)]
    [InlineData("sensor * 2", true)]
    public void MathsCannotTurnMissingInputOrErrorIntoZero(string expression, bool expected)
    {
        var rows = MathsEnricher.Apply(Track(), [
            new MathsChannelDefinition { Id = "calc", Expression = expression },
            new MathsChannelDefinition { Id = "derived", Expression = "calc + 1" }]);
        Assert.Equal(expected, Check(rows, 15, "derived").Pass);
    }

    [Theory]
    [InlineData("[]", false)]
    [InlineData("[null]", false)]
    [InlineData("[0]", true)]
    public void GSpot_PlaceholdersAndRealZeroDiffer(string acc, bool expected)
    {
        using var props = JsonDocument.Parse("""
            [{"name":"serverTime","pos":0},{"name":"latitude","pos":1},{"name":"longitude","pos":2},{"name":"acc","pos":3}]
            """);
        var index = GSpotPropertyIndex.FromPropertiesBody(props.RootElement);
        var rows = Enumerable.Range(0, 4).Select(i =>
        {
            using var json = JsonDocument.Parse(FormattableString.Invariant($"[{i*1000},{Lat(i*10):R},121,{acc}]"));
            Assert.True(GSpotParser.TryMap(json.RootElement, index, i, out var row, out _, out _));
            return row!;
        }).ToArray();
        Assert.Equal(expected, Check(rows, 15, ChannelIds.Longacc).Pass);
    }

    [Fact]
    public void RepeatedConditionNames_CsvShowsBothVerdicts()
    {
        var at = Gate(15);
        var rules = new[] { 0, 11 }.Select(n => new GatePassCondition
            { AtGateId = at.Id, ChannelId = "sensor", Min = n, Max = n }).ToArray();
        var run = Assert.Single(GateRunEngine.Compute(Track(), Gate(11), Gate(29), rules, _ => at));
        Assert.False(run.Pass);
        Assert.Contains("2", run.FailReason);
        var csv = TestResultsCsvExporter.BuildCsv([run], TestDefinition.Gate());
        Assert.Contains(",0.00,1,0.00,0", csv);
    }

    [Fact]
    public void EntryFilterUsesInterpolatedStartNotEndpoints()
    {
        var rows = new[] {
            new VehicleSample { Latitude = Lat(0), Longitude = 121, Timestamp = 0,
                SpeedKph = 20, Channels = new Dictionary<string, double> { [ChannelIds.Velocity] = 20 } },
            new VehicleSample { Latitude = Lat(10), Longitude = 121, Timestamp = 1000,
                SpeedKph = 40, Channels = new Dictionary<string, double> { [ChannelIds.Velocity] = 40 } },
            Row(2, 20)
        };
        Assert.Single(GateRunEngine.Compute(rows, Gate(5), Gate(15), 29, 31));
        Assert.Empty(GateRunEngine.Compute(rows, Gate(5), Gate(15), 19, 21));
    }

    [Theory]
    [InlineData("", "40", "Min")]
    [InlineData("one", "40", "Min")]
    [InlineData("-1", "NaN", "Max")]
    [InlineData("-1", "1e999", "Max")]
    [InlineData("5", "4", "Min")]
    [InlineData("0", "", "Max")]
    public void Settings_RetainBadSecondRowAndExplainInCsv(string min, string max, string field)
    {
        var gate = Gate(15);
        var dto = new TestResultsSettingsDto { Type = "Gate", PassConditions = [
            new() { ChannelId = "sensor", MinText = "0", MaxText = "0", AtGateId = gate.Id },
            new() { ChannelId = "sensor", MinText = min, MaxText = max, AtGateId = gate.Id }] };
        var restored = JsonSerializer.Deserialize<TestResultsSettingsDto>(JsonSerializer.Serialize(dto))!;
        var conditions = restored.PassConditions.Select(GatePassCondition.FromSettings).ToArray();
        var run = Assert.Single(GateRunEngine.Compute(Track(), Gate(11), Gate(29), conditions, _ => gate));
        Assert.False(run.Pass);
        Assert.True(run.PassMeasurements[0].InRange);
        Assert.False(run.PassMeasurements[1].InRange);
        Assert.Contains("Rule 2", run.FailReason);
        Assert.Contains(field, run.FailReason);
        Assert.Contains(run.FailReason, TestResultsCsvExporter.BuildCsv([run], TestDefinition.Gate()));
    }

    [Fact]
    public void Settings_AbsentRowDiffersFromOmittedFieldsAndMissingGate()
    {
        var gate = Gate(15);
        var start = Gate(11);
        var end = Gate(29);
        Assert.True(Assert.Single(GateRunEngine.Compute(Track(), start, end, [], null)).Pass);
        var raw = JsonSerializer.Deserialize<PassConditionSettingsDto>("{}")!;
        raw.AtGateId = gate.Id;
        var omitted = GatePassCondition.FromSettings(raw);
        Assert.NotNull(omitted.ValidationError);
        var orphan = GatePassCondition.FromSettings(new()
            { AtGateId = Guid.NewGuid(), ChannelId = "sensor", MinText = "-1", MaxText = "40" });
        var run = Assert.Single(GateRunEngine.Compute(Track(), start, end, [orphan], _ => gate));
        Assert.False(run.Pass);
        Assert.Contains("At-gate", run.FailReason);
    }

    [Fact]
    public void GateIncremental_SameAsBatchAndNoDuplicateEndpoint()
    {
        var start = Gate(10);
        var end = Gate(30);
        var at = Gate(10);
        var rule = new GatePassCondition { AtGateId = at.Id, ChannelId = "sensor", Min = 0, Max = 0 };
        var rows = new[] { Row(0,0), Row(1,10), Row(2,20), Row(3,30), Row(4,40) };
        var scan = new LiveRunScan();
        var incremental = new List<TestRunResult>();
        for (int i = 2; i <= rows.Length; i++)
            incremental.AddRange(GateRunEngine.Compute(rows[..i], start, end, [rule], _ => at, null, null, scan));
        var batch = GateRunEngine.Compute(rows, start, end, [rule], _ => at);
        Assert.True(Assert.Single(incremental).Pass);
        Assert.Equal(JsonSerializer.Serialize(batch), JsonSerializer.Serialize(incremental));
    }

    [Fact]
    public void SubMillisecondFinishCannotLeakToALaterCrossing()
    {
        var run = Check([..Track(), Row(4, 0)], 25, from: 11, to: 11.004);
        Assert.False(run.Pass);
        Assert.Equal(1100, run.EndTimestampMs);
        Assert.Contains("resolution", run.FailReason);
    }

    [Fact]
    public void GradeCannotCertifyDefaultAltitudeOrEraseVehicleBoundaries()
    {
        var rows = SlopeEnricher.EnrichAll(SampleEnricher.EnrichAll(Track()));
        Assert.False(Check(rows, 15, ChannelIds.SlopePct).Pass);
        var mixed = Track();
        mixed[2] = Row(2, 20, vehicle: "B");
        rows = SlopeEnricher.EnrichAll(SampleEnricher.EnrichAll(mixed));
        Assert.Equal("B", rows[2].VehicleId);
        // Neither vehicle has a continuous segment spanning the two gates.
        Assert.Empty(GateRunEngine.Compute(rows, Gate(11), Gate(29)));
    }

    [Fact]
    public void KmlExtendedData_DoesNotShiftWhenASlotIsEmpty()
    {
        var pairs = KmlTrackImporter.ParseGxTrackExtendedData("10,1;;0,1;0,2;");
        Assert.Equal(4, pairs.Count);
        Assert.Null(pairs[1].Speed);
        Assert.Null(pairs[1].Acc);
        Assert.Equal(0d, pairs[2].Speed);
    }

    [Fact]
    public void GSpotUnknownExtensions_AreNotGyroEvenAfterRecording()
    {
        var props = new[] { "serverTime", "latitude", "longitude", "speed", "exts" };
        var index = GSpotPropertyIndex.FromPropertiesBody(
            JsonSerializer.SerializeToElement(props.Select((name, pos) => new { name, pos })));
        var rows = Enumerable.Range(0, 4).Select(i =>
        {
            object[] data = [i * 1000, Lat(i * 10), 121, 36, new[] { 0, 0, 0 }];
            Assert.True(GSpotParser.TryMap(JsonSerializer.SerializeToElement(data), index, i, out var row, out _, out _));
            return row!;
        }).ToArray();
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.vbo");
        try
        {
            using (var writer = new VboRecorder(path))
                foreach (var row in rows) Assert.True(writer.TryWrite(row));
            Assert.False(Check(rows, 15, ChannelIds.YawRate).Pass);
            Assert.False(Check(new VboReader(path).ReadAll(), 15, ChannelIds.YawRate).Pass);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void VboAmbiguousShortRow_IsNotMeasurementEvidence()
    {
        var path = Path.GetTempFileName();
        try
        {
            var rows = Enumerable.Range(0, 4).Select(i =>
                FormattableString.Invariant($"00000{i}.000 {Lat(i * 10) * 60:R} -7260 36 {(i == 1 ? "" : "0")} 0"));
            File.WriteAllText(path, "[column names]\ntime lat long velocity Longacc Latacc\n[data]\n" + string.Join('\n', rows));
            var run = Check(new VboReader(path).ReadAll(), 15, ChannelIds.Longacc);
            Assert.False(run.Pass);
            Assert.Contains("ambiguous", run.FailReason);
        }
        finally { File.Delete(path); }
    }
}
