namespace Chassis_Master_Test_Suite.Core;

/// <summary>
/// 通道目录 + 当前可用集合。
///
/// 目录以真实 Racelogic 导出（ons shot 7.vbo）的 [column names] 为基准；
/// UI 下拉只展示 <see cref="Available"/>，绝不列出当前数据集没有的通道。
/// </summary>
public sealed class ChannelRegistry
{
    /// <summary>合成时间轴，始终可选作 X。</summary>
    /// <remarks>
    /// 必须声明在 <see cref="Instance"/> 之前：C# 静态字段按文本顺序初始化，
    /// 若 Instance 先 new()，构造里 SetLiveCore 读到的 AxisTime 仍是 null，
    /// 会把空槽塞进 Available，启动时 DefaultPlotChannelId/IsAvailable 直接 NRE。
    /// </remarks>
    public static ChannelInfo AxisTime { get; } =
        new(ChannelIds.AxisTime, "Time", "Beijing", isSyntheticTime: true);

    public static ChannelInfo ElapsedTest { get; } =
        new(ChannelIds.ElapsedTest, "Test Elapsed", "s");

    public static ChannelInfo DistanceTraveled { get; } =
        new(ChannelIds.DistanceTraveled, "Distance Traveled", "m");

    public static ChannelInfo SlopePct { get; } =
        new(ChannelIds.SlopePct, "Slope %", "%");

    /// <summary>
    /// Live UDP / GSpot / Simulator / Remote core channel ids (no synthetic Time).
    /// Declared before <see cref="Instance"/> so SetLiveCore in the ctor does not NRE.
    /// </summary>
    public static IReadOnlyList<string> LiveCoreChannelIds { get; } = new[]
    {
        ChannelIds.Velocity,
        ChannelIds.Longacc,
        ChannelIds.Latacc,
        ChannelIds.ZAccel,
        ChannelIds.YawRate,
        ChannelIds.Heading,
        ChannelIds.Latitude,
        ChannelIds.Longitude,
        ChannelIds.Height,
        ChannelIds.ElapsedTest,
        ChannelIds.DistanceTraveled
    };

    public static ChannelRegistry Instance { get; } = new();

    private readonly Dictionary<string, ChannelInfo> _catalog =
        new(StringComparer.OrdinalIgnoreCase);

    private List<ChannelInfo> _available = new();

    private ChannelRegistry()
    {
        SeedCatalogFromOnsShot7();
        SetLiveCore();
    }

    /// <summary>目录中全部已知通道（含 live 核心与 VBO 扩展）。</summary>
    public IReadOnlyCollection<ChannelInfo> Catalog => _catalog.Values;

    /// <summary>当前可选通道（含合成 Time）。</summary>
    public IReadOnlyList<ChannelInfo> Available => _available;

    /// <summary>可用于曲线 Y 轴的通道（排除合成 Time）。</summary>
    public IReadOnlyList<ChannelInfo> AvailablePlotChannels =>
        _available.Where(c => c is { IsSyntheticTime: false }).ToList();

    /// <summary>默认 Y 通道（优先 velocity）。</summary>
    public string DefaultPlotChannelId
    {
        get
        {
            if (IsAvailable(ChannelIds.Velocity))
                return ChannelIds.Velocity;

            var first = AvailablePlotChannels.FirstOrDefault();
            return first?.Id ?? ChannelIds.Velocity;
        }
    }

    public event EventHandler? AvailableChanged;

    public bool IsAvailable(string channelId) =>
        channelId is not null &&
        _available.Any(c =>
            c is not null &&
            string.Equals(c.Id, channelId, StringComparison.OrdinalIgnoreCase));

    public bool TryGet(string channelId, out ChannelInfo info)
    {
        var match = _available.FirstOrDefault(c =>
            c is not null &&
            string.Equals(c.Id, channelId, StringComparison.OrdinalIgnoreCase));

        if (match is not null)
        {
            info = match;
            return true;
        }

        if (_catalog.TryGetValue(channelId, out info!))
            return true;

        info = new ChannelInfo(channelId, Humanize(channelId), "");
        return false;
    }

    public string GetDisplayName(string channelId) =>
        TryGet(channelId, out var info) ? info.DisplayName : Humanize(channelId);

    public string GetUnit(string channelId) =>
        TryGet(channelId, out var info) ? info.Unit : "";

    /// <summary>实时 UDP / GSpot / Simulator 仅有核心通道。</summary>
    public void SetLiveCore()
    {
        SetAvailable(LiveCoreChannelIds);
    }

    /// <summary>
    /// CMTS Remote: live core ∪ keys seen on stream.sample / device.status.
    /// Replaces Available (like VBO), always keeps live core.
    /// </summary>
    public void SetFromRemoteKeys(IEnumerable<string>? extraKeys = null)
    {
        var ids = LiveCoreChannelIds
            .Concat(extraKeys ?? Array.Empty<string>())
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Where(IsRemoteCurvesAvailableKey)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        SetAvailable(ids);
    }

    /// <summary>
    /// Progressive discovery: add remote keys to Available without removing existing.
    /// Used as samples/status arrive after <see cref="SetLiveCore"/>.
    /// </summary>
    public void MergeRemoteKeys(IEnumerable<string> keys)
    {
        var pending = keys
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Where(IsRemoteCurvesAvailableKey)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(id => !IsAvailable(id))
            .ToList();

        if (pending.Count == 0)
            return;

        EnsureCatalogSynthetic();
        var list = _available.ToList();

        foreach (var id in pending)
        {
            if (string.Equals(id, ChannelIds.AxisTime, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, ChannelIds.ElapsedTest, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, ChannelIds.DistanceTraveled, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!_catalog.TryGetValue(id, out var info))
            {
                info = new ChannelInfo(id, Humanize(id), GuessUnit(id));
                _catalog[id] = info;
            }

            list.Add(info);
        }

        _available = list;
        AvailableChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 按已加载 VBO 的 [column names] 设置可用通道。
    /// 文件里没有的通道不会出现在下拉中。
    /// </summary>
    public void SetFromVboColumns(IEnumerable<string> columnNames)
    {
        var ids = columnNames
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Where(n => !VehicleHeadingResolver.IsInternalChannel(n) &&
                !string.Equals(n, SampleEnricher.RemoteDistanceColumn, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        SetAvailable(ids);
    }

    private void SetAvailable(IEnumerable<string> channelIds)
    {
        var list = new List<ChannelInfo>();
        if (AxisTime is not null)
            list.Add(AxisTime);

        // 合成通道始终可选（线上/线下均有）
        EnsureCatalogSynthetic();
        list.Add(ElapsedTest);
        list.Add(DistanceTraveled);

        foreach (var id in channelIds)
        {
            if (string.Equals(id, ChannelIds.AxisTime, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, ChannelIds.ElapsedTest, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(id, ChannelIds.DistanceTraveled, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!_catalog.TryGetValue(id, out var info))
            {
                info = new ChannelInfo(id, Humanize(id), GuessUnit(id));
                _catalog[id] = info;
            }

            list.Add(info);
        }

        _available = list;
        AvailableChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 用核心物理量填充 Channels 字典（live 源与 VBO 映射共用）。
    /// </summary>
    public static Dictionary<string, double> BuildCoreChannelMap(
        double speedKph,
        double longitudinalAcceleration,
        double lateralAcceleration,
        double verticalAcceleration,
        double yawRate,
        double heading,
        double latitude,
        double longitude,
        double altitude)
    {
        return new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            [ChannelIds.Velocity] = speedKph,
            [ChannelIds.Longacc] = longitudinalAcceleration,
            [ChannelIds.Latacc] = lateralAcceleration,
            [ChannelIds.ZAccel] = verticalAcceleration,
            [ChannelIds.YawRate] = yawRate,
            [ChannelIds.Heading] = heading,
            [ChannelIds.Latitude] = latitude,
            [ChannelIds.Longitude] = longitude,
            [ChannelIds.Height] = altitude
        };
    }

    private void EnsureCatalogSynthetic()
    {
        _catalog[ChannelIds.ElapsedTest] = ElapsedTest;
        _catalog[ChannelIds.DistanceTraveled] = DistanceTraveled;
        _catalog[ChannelIds.SlopePct] = SlopePct;
    }

    private void SeedCatalogFromOnsShot7()
    {
        // 列名来自 D:\CMTS\ons shot 7.vbo 的 [column names]（58 列）。
        // 单位：已知的按 CMTS 内部约定；VBO [channel units] 段不可信，不照抄。
        void Add(string id, string display, string unit) =>
            _catalog[id] = new ChannelInfo(id, display, unit);

        Add("sats", "Satellites", "count");
        Add("phone.satellites.visible", "Satellites Visible", "count");
        Add("phone.satellites.used", "Satellites Used", "count");
        Add("phone.pressure", "Pressure", "mbar");
        Add("phone.accel.x", "Phone Accel X", "m/s2");
        Add("phone.accel.y", "Phone Accel Y", "m/s2");
        Add("phone.accel.z", "Phone Accel Z", "m/s2");
        Add("vehicle.accel.x", "Vehicle Accel X", "m/s2");
        Add("vehicle.accel.y", "Vehicle Accel Y", "m/s2");
        Add("vehicle.accel.z", "Vehicle Accel Z", "m/s2");
        Add("phone.gyro.x", "Phone Gyro X", "rad/s");
        Add("phone.gyro.y", "Phone Gyro Y", "rad/s");
        Add("phone.gyro.z", "Phone Gyro Z", "rad/s");
        Add("vehicle.gyro.x", "Vehicle Gyro X", "rad/s");
        Add("vehicle.gyro.y", "Vehicle Gyro Y", "rad/s");
        Add("vehicle.gyro.z", "Vehicle Gyro Z", "rad/s");
        Add("vehicle.attitude.roll", "Vehicle Roll", "deg");
        Add("vehicle.attitude.pitch", "Vehicle Pitch", "deg");
        Add("vehicle.attitude.yaw", "Vehicle Yaw", "deg");
        Add("phone.attitude.pitch", "Phone Pitch", "deg");
        Add("phone.attitude.roll", "Phone Roll", "deg");
        Add("phone.attitude.azimuth", "Phone Azimuth", "deg");
        Add("phone.attitude.headingAcc", "Phone Heading Acc", "deg");
        Add("phone.rotation_vector.x", "Phone RotVec X", "");
        Add("phone.rotation_vector.y", "Phone RotVec Y", "");
        Add("phone.rotation_vector.z", "Phone RotVec Z", "");
        Add("phone.rotation_vector.w", "Phone RotVec W", "");
        Add("phone.rotation_vector.headingAcc", "Phone RotVec Heading Acc", "rad");
        Add("phone.gps.lat", "Phone GPS Lat", "deg");
        Add("phone.gps.lon", "Phone GPS Lon", "deg");
        Add("phone.gps.alt", "Phone GPS Alt", "m");
        Add("phone.gps.speed", "Phone GPS Speed", "m/s");
        Add("phone.gps.bearing", "Phone GPS Bearing", "deg");
        Add("phone.gps.horizAcc", "Phone GPS Horiz Acc", "m");
        Add("phone.gps.vertAcc", "Phone GPS Vert Acc", "m");
        Add("phone.gps.speedAcc", "Phone GPS Speed Acc", "m/s");
        Add("time", "VBO Time", "HHMMSS");
        Add(ChannelIds.Latitude, "Latitude", "deg");
        Add(ChannelIds.Longitude, "Longitude", "deg");
        Add(ChannelIds.Velocity, "Speed", "km/h");

        // CMTS-Simulator telemetry.csv originals (GuessUnit would mis-label *speed* as km/h).
        Add("speedMps", "Signed Speed", "m/s");
        Add("groundSpeedMps", "Ground Speed", "m/s");
        Add("simTimeS", "Sim Time", "s");
        Add("eastM", "East", "m");
        Add("northM", "North", "m");
        Add("upM", "Up", "m");
        Add("accelMps2", "Long Accel (sim)", "m/s²");
        Add("lateralAccelMps2", "Lat Accel (sim)", "m/s²");
        Add("verticalAccelMps2", "Vert Accel (sim)", "m/s²");
        Add("yawRad", "Yaw", "rad");
        Add("yawRateRadS", "Yaw Rate (sim)", "rad/s");
        Add("gear", "Gear", "");
        Add("driveTorqueFLNm", "Drive Torque FL", "N·m");
        Add("driveTorqueFRNm", "Drive Torque FR", "N·m");
        Add("driveTorqueRLNm", "Drive Torque RL", "N·m");
        Add("driveTorqueRRNm", "Drive Torque RR", "N·m");
        Add("tcsActive", "TCS Active", "");
        Add("tcsEnabled", "TCS Enabled", "");
        Add(ChannelIds.Heading, "Heading", "deg");
        Add(ChannelIds.Height, "Altitude", "m");
        Add(ChannelIds.SlopePct, "Slope %", "%");
        Add("vert-vel", "Vertical Velocity", "km/h");
        Add(ChannelIds.Longacc, "Longitudinal Accel", "m/s²");
        Add(ChannelIds.Latacc, "Lateral Accel", "m/s²");
        Add("Solution_Type", "Solution Type", "");
        Add("Velocity_Quality", "Velocity Quality", "");
        Add("event-1", "Event 1", "s");
        Add("Exported_Elapsed_time_2", "Elapsed Time 2", "s");
        Add("Exported_Distance_2", "Distance 2", "m");
        Add("Exported_Lateral_acceleration_2", "Lateral Accel 2", "g");
        Add("Exported_Longitudinal_acceleration_2", "Longitudinal Accel 2", "g");
        Add("Exported_Relative_height_2", "Relative Height 2", "m");
        Add("Exported_Gradient_2", "Gradient 2", "%");
        Add("Exported_Radius_of_turn_2", "Radius of Turn 2", "m");
        Add("Exported_Elapsed_time", "Elapsed Time", "s");
        Add("Exported_Distance", "Distance", "m");
        Add("Exported_Lateral_acceleration", "Lateral Accel (Exp)", "g");
        Add("Exported_Longitudinal_acceleration", "Longitudinal Accel (Exp)", "g");
        Add("Exported_Relative_height", "Relative Height", "m");
        Add("Exported_Gradient", "Gradient", "%");
        Add("Exported_Radius_of_turn", "Radius of Turn", "m");
        Add("InternalAD2", "Internal AD2", "");
        Add("DualStatus", "Dual Status", "");
        Add("True_Head", "True Heading", "deg");
        Add("Lat._Vel.", "Lateral Velocity", "km/h");
        Add("Lng._Vel.", "Longitudinal Velocity", "km/h");
        Add("RobotHead", "Robot Heading", "deg");
        Add(ChannelIds.YawRate, "Yaw Rate", "deg/s");
        Add("Slip_Angle", "Slip Angle", "deg");
        Add("Pos_X", "Pos X", "m");
        Add("Pos_Y", "Pos Y", "m");
        Add("Pos_Z", "Pos Z", "m");
        Add("YawRate", "Yaw Rate (IMU)", "deg/s");
        Add("X_Accel", "X Accel", "m/s²");
        Add("Y_Accel", "Y Accel", "m/s²");
        Add("Temp", "Temperature", "°C");
        Add("PitchRate", "Pitch Rate", "deg/s");
        Add("RollRate", "Roll Rate", "deg/s");
        Add(ChannelIds.ZAccel, "Vertical Accel", "m/s²");
        Add("ADC_CH2", "ADC CH2", "V");
        Add("IMU_Kalman_Filter_Status", "IMU Kalman Status", "");
        Add("Exported_CustomBrakeTrigger", "Custom Brake Trigger", "");
        Add("Exported_Speed.", "Speed (Maths)", "km/h");
        Add("Exported_Lat_Acc_Smoothed", "Lat Acc Smoothed", "g");
        Add("Exported_Centre_Line_Deviation", "Centre Line Deviation", "m");
        Add("Exported_CustomBrakeTrigger_2", "Custom Brake Trigger 2", "");
        Add("Exported_Speed._2", "Speed Maths 2", "km/h");
        Add("Exported_Lat_Acc_Smoothed_2", "Lat Acc Smoothed 2", "g");
        Add("Exported_Centre_Line_Deviation_2", "Centre Line Deviation 2", "m");
        Add("Exported_Y_Accel_Smoothed", "Y Accel Smoothed", "g");
        Add("Exported_X_Accel_Smoothed", "X Accel Smoothed", "g");
        Add("Exported_Long_Acc_Smoothed", "Long Acc Smoothed", "g");
    }


    /// <summary>
    /// Remote Curves Available: keep vehicle.* / core; drop phone.* and sats alias.
    /// Mirrors CMTSRemoteParser.IsCurvesAvailableKey without a Communication→Core cycle.
    /// </summary>
    /// <summary>True if id may appear in Remote Curves Available (not phone.* / sats).</summary>
    public static bool IsRemoteCurvesAvailableKey(string channelId)
    {
        if (channelId.StartsWith("phone.", StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.Equals(channelId, "sats", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    private static string Humanize(string id)
    {
        return id
            .Replace('_', ' ')
            .Replace('-', ' ')
            .Replace('.', ' ')
            .Trim();
    }

    private static string GuessUnit(string id)
    {
        if (id.Contains("pressure", StringComparison.OrdinalIgnoreCase))
            return "mbar";

        if (id.Contains("satellite", StringComparison.OrdinalIgnoreCase) ||
            id.Equals("sats", StringComparison.OrdinalIgnoreCase))
            return "count";

        // phone.gps.* before generic speed/alt/bearing rules (Live GPS is m/s + m).
        if (id.StartsWith("phone.gps.", StringComparison.OrdinalIgnoreCase))
        {
            if (id.EndsWith(".lat", StringComparison.OrdinalIgnoreCase) ||
                id.EndsWith(".lon", StringComparison.OrdinalIgnoreCase) ||
                id.EndsWith(".bearing", StringComparison.OrdinalIgnoreCase))
                return "deg";
            if (id.EndsWith(".speed", StringComparison.OrdinalIgnoreCase) ||
                id.EndsWith(".speedAcc", StringComparison.OrdinalIgnoreCase))
                return "m/s";
            if (id.EndsWith(".alt", StringComparison.OrdinalIgnoreCase) ||
                id.EndsWith(".horizAcc", StringComparison.OrdinalIgnoreCase) ||
                id.EndsWith(".vertAcc", StringComparison.OrdinalIgnoreCase))
                return "m";
            return "";
        }

        if (id.StartsWith("phone.rotation_vector.", StringComparison.OrdinalIgnoreCase))
        {
            if (id.EndsWith(".headingAcc", StringComparison.OrdinalIgnoreCase))
                return "rad";
            return "";
        }

        if (id.Contains("gyro", StringComparison.OrdinalIgnoreCase))
            return "rad/s";

        if (id.Contains("attitude", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("azimuth", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("headingAcc", StringComparison.OrdinalIgnoreCase) ||
            id.EndsWith(".roll", StringComparison.OrdinalIgnoreCase) ||
            id.EndsWith(".pitch", StringComparison.OrdinalIgnoreCase) ||
            id.EndsWith(".yaw", StringComparison.OrdinalIgnoreCase))
            return "deg";

        if (id.Contains("phone.accel", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("vehicle.accel", StringComparison.OrdinalIgnoreCase))
            return "m/s2";

        if (id.Contains("accel", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("Accel", StringComparison.OrdinalIgnoreCase) ||
            id.EndsWith("acc", StringComparison.OrdinalIgnoreCase))
            return "g";

        // Simulator / SI names before the generic VBO speed→km/h guess.
        if (id.EndsWith("Mps2", StringComparison.OrdinalIgnoreCase) ||
            id.EndsWith("_mps2", StringComparison.OrdinalIgnoreCase))
            return "m/s²";
        if (id.EndsWith("Mps", StringComparison.OrdinalIgnoreCase) ||
            id.EndsWith("_mps", StringComparison.OrdinalIgnoreCase) ||
            id.EndsWith("SpeedMps", StringComparison.OrdinalIgnoreCase))
            return "m/s";

        if (id.Contains("speed", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("vel", StringComparison.OrdinalIgnoreCase) ||
            id.Equals("velocity", StringComparison.OrdinalIgnoreCase))
            return "km/h";

        if (id.Contains("Rate", StringComparison.OrdinalIgnoreCase))
            return "deg/s";

        if (id.Contains("head", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("Angle", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("bearing", StringComparison.OrdinalIgnoreCase))
            return "deg";

        if (id.Contains("height", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("alt", StringComparison.OrdinalIgnoreCase) ||
            id.Contains("Distance", StringComparison.OrdinalIgnoreCase) ||
            id.StartsWith("Pos_", StringComparison.OrdinalIgnoreCase))
            return "m";

        return "";
    }

    private readonly HashSet<string> _syncedMathsIds = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Merge maths channels into Available (does not replace existing).</summary>
    public void MergeMathsChannels(IEnumerable<(string Id, string Display, string Unit)> maths)
    {
        SyncMathsChannels(maths);
    }

    /// <summary>
    /// Replace previously synced maths channels on Available with the current set
    /// (add / update / remove). Safe to call with an empty list.
    /// </summary>
    public void SyncMathsChannels(IEnumerable<(string Id, string Display, string Unit)> maths)
    {
        var mathsList = maths.ToList();
        var mathsIds = new HashSet<string>(
            mathsList.Select(m => m.Id),
            StringComparer.OrdinalIgnoreCase);

        var list = _available
            .Where(ch =>
                !_syncedMathsIds.Contains(ch.Id) ||
                mathsIds.Contains(ch.Id))
            .ToList();

        foreach (var (id, display, unit) in mathsList)
        {
            var info = new ChannelInfo(id, display, unit);
            _catalog[id] = info;

            var idx = list.FindIndex(ch =>
                string.Equals(ch.Id, id, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
                list[idx] = info;
            else
                list.Add(info);
        }

        _syncedMathsIds.Clear();
        foreach (var id in mathsIds)
            _syncedMathsIds.Add(id);

        _available = list;
        AvailableChanged?.Invoke(this, EventArgs.Empty);
    }

}
