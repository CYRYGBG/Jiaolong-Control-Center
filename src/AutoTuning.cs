using System;
using System.Collections.Generic;
using System.Threading;
using BLD.WMIOperation;
using GamingControlCenter.Provider;

namespace GamingControlCenter;

/// <summary>
/// 自动调节：风扇上限和处理器功耗墙跟着电脑负载走。
/// <list type="bullet">
/// 安静状态：低负载时。功耗墙 35 W，风扇上限 22（处理器风扇 2225 转左右）。
/// 放开状态：负载升高后（主要是游戏）。显卡性能完整保留，处理器功耗墙 55 W，温度墙 95 ℃，
/// 风扇上限 35（3500 转）。显卡持续温度限频或达到备用温度门槛（本机 89 ℃）时加转速，
/// 每次加 3，最多 50；显卡降下来一分钟以上每次减 3。
/// 处理器的很多核持续跑满时（全核的游戏、解压、编译）：先把风扇上限提到 44，功耗墙每 20 秒加一档：
/// 65、80 W，温度有余量才进 95 W。80 W 以内优先保持 4400 转，超温或显卡热仍加速；
/// 不再满载 60 秒后功耗墙回到 55 W、风扇上限回到 35。
/// 少线程负载下，不单凭处理器温度加转速。显卡达到门槛仍会加速。
/// </list>
/// 固件在游戏模式里接受的风扇上限是 35–50（更低反而会转到 4300 转左右）。
/// </summary>
public static class AutoTuning
{
	public const byte Spl = 35;

	public const byte Wall = 99;

	/// <summary>
	/// 安静状态的风扇上限。22 是固件接受的最小值（20 及以下反而会转到 2700 转左右）。
	/// 实测：上限 24 时处理器风扇在电脑很闲的情况下会在 2360 和 2470 转之间来回跳（听起来像呼吸），
	/// 上限 22 时风扇贴在最低转速 2225 转上，波动只有 ±7 转。
	/// </summary>
	public const byte CeilingQuiet = 22;

	public const byte HighSpl = 55;

	/// <summary>
	/// 放开状态的温度墙。95 ℃ 是处理器自己的降频温度；写 97 时实测全核负载会一直停在 97 ℃，
	/// 所以改成 95，让固件在处理器开始降频之前就把功耗收住。
	/// </summary>
	public const byte HighWall = 95;

	/// <summary>放开状态的风扇上限：起步值、最大值、每次调整的幅度。</summary>
	public const byte CeilingHigh = 35;

	public const byte CeilingHighMax = 50;

	private const byte CeilingStep = 3;

	/// <summary>
	/// 放开状态下处理器功耗墙的几档（W）。平时用第一档：发热少，3500 转就够。
	/// 处理器的很多核持续跑满时逐档往上加，最后一档是官方全功耗的水平（这台机器长时 95–105 W）。
	/// </summary>
	private static readonly byte[] HighPowerSteps = { HighSpl, 65, 80, 95 };

	/// <summary>占用率到了这个程度的逻辑处理器算“跑满”。</summary>
	private const double BusyProcessorPercent = 70.0;

	/// <summary>
	/// 至少这么多逻辑处理器跑满，55 W 的功耗墙才会压住性能。
	/// </summary>
	private const int BusyProcessorsUp = 6;

	private const int BusyProcessorsDown = 3;

	/// <summary>跑满要持续这么久才加一档：解压、编译这类几十秒的忙一下最多加一两档就过去了。</summary>
	private const int BusyHoldSeconds = 30;

	// 24 线程时 55 W 约 3.5 GHz，80 W 约 4.1 GHz。大量核心持续忙时提前进入分档。
	private const int ParallelProcessors = 12;
	private const int ParallelHoldSeconds = 15;
	private const int CoolIdleSeconds = 20;
	private const int FanSettleSeconds = 30;

	private const int PowerStepIntervalSeconds = 20;

	private const int PowerIdleSeconds = 60;

	/// <summary>处理器温度到了这里说明散热已经跟不上了（处理器自己在 95 ℃ 就开始降频），退一档。</summary>
	private const int PowerHotCelsius = 96;

	/// <summary>因为太热退过一档之后，这段时间内不再往上加，免得功耗来回跳。</summary>
	private const int PowerCooldownSeconds = 300;

	/// <summary>处理器很多核跑满时，风扇上限先提到这里，再开始加功耗（实测 65 W 在 3500 转时处理器就到 97 ℃）。</summary>
	private const byte BusyCeiling = 44;

	/// <summary>风扇上限在顶上待够这么久还持续 96 ℃ 以上，才把功耗退一档（温度读数有十几秒的滞后）。</summary>
	private const int FanAtMaxSeconds = 40;

	/// <summary>显卡低负载功耗条件，还要结合温度、占用和持续时间判断。</summary>
	private const double GpuWattsCalm = 30.0;

	private const byte ModeHigh = 0;

	private const byte ModeQuiet = 2;

	private const byte PowerClose = 0;

	private const byte PowerOpen = 1;

	private const byte PowerSpl = 2;

	private const byte PowerSppt = 3;

	private const byte PowerWall = 4;

	// 回到安静要等的时间（负载下去后要持续低负载多久）：
	//   程序启动后第一次 30 秒；平时 120 秒；短促的一下负载（不到 20 秒）只等 45 秒。
	// 防止风扇一阵一阵：安静状态没维持到 10 分钟就又得放开，说明负载是断断续续的，
	// 下一次等待时间翻倍（最多 15 分钟）；安静状态维持满 10 分钟后恢复成 120 秒。
	// QuietHoldSeconds 可以用环境变量 JIAOLONG_QUIET_HOLD 改小，只用于测试。
	private static readonly int QuietHoldSeconds = ReadOverride("JIAOLONG_QUIET_HOLD", 120);

	private static readonly int StartObserveSeconds = ReadOverride("JIAOLONG_OBSERVE", 60);

	private const int ToggleObserveSeconds = 5;

	private const int FirstQuietHoldSeconds = 30;

	private const int ShortBurstHoldSeconds = 45;

	private const int SustainedLoadSeconds = 20;

	private const int StableQuietSeconds = 600;

	private const int MaxHoldSeconds = 900;

	private const int ValuesRefreshSeconds = 600;

	private const int HighHoldSeconds = 3;

	private const int HotCelsius = 96;

	private const int HotReadings = 3;

	private const int StateCheckSeconds = 6;

	private const int ReapplyIntervalSeconds = 30;

	private const int SelfWriteGraceSeconds = 6;

	// 放开状态下风扇上限按温度调整的门槛
	private const int HighTempUp = 93;

	// 80 W / 4400 转与 95 W / 5000 转的热机吞吐量接近。温度墙不变，
	// 只有连续五个有效读数低于温度墙才允许最后一档。越过温度墙仍优先加风量。
	private const int HeadroomReadings = 5;

	/// <summary>
	/// 备用门槛取驱动的 slowdown 阈值减 2 ℃（本机 91 − 2 = 89 ℃），读不到时用 89 ℃。
	/// 图吧 GpuTest 下 86–88 ℃ 已出现软件温度限频，优先响应实际的 NVML 温度限频事件。
	/// </summary>
	private const int GpuSlowdownMargin = 2;

	private static int GpuTempUp => ((Sensors.GpuSlowdownCelsius > GpuSlowdownMargin) ? (Sensors.GpuSlowdownCelsius - GpuSlowdownMargin) : 89);

	/// <summary>只因为显卡加的转速，显卡降到门槛以下这么多度、持续一分钟，才每次减 3。</summary>
	private const int GpuTempFallMargin = 3;

	private const int HighTempDown = 85;

	private const int GpuTempDown = 75;

	private const int HotHighReadings = 3;

	private const int CoolSeconds = 60;

	private const int CeilingUpIntervalSeconds = 10;

	private const int CeilingDownIntervalSeconds = 60;

	private const double CpuQuiet = 20.0;

	private const double CpuHigh = 28.0;

	private const double CpuHighFast = 40.0;

	private const double CpuBurst = 60.0;

	private const double GpuWattsQuiet = 24.0;

	private const double GpuWattsHigh = 40.0;

	private const double GpuWattsSpike = 50.0;

	// GpuTest 1080p：安静状态下显卡占用 100%，功耗只有约 30 W，达不到 40 W。
	// 同时要求有实际功耗并持续数秒，避免桌面瞬时高占用触发。
	private const int GpuBusyPercent = 90;
	private const int GpuBusySeconds = 5;
	private const double GpuBusyWatts = 25.0;

	public static bool Enabled => _enabled;

	/// <summary>当前处于安静状态。</summary>
	public static bool Quiet => _quiet;

	/// <summary>当前的固件状态是自动调节设置的（或者启动时接手的）。</summary>
	public static bool Owned => _owned;

	/// <summary>放开状态下现在的风扇上限（界面上显示的风扇转速用的就是它）。</summary>
	public static byte HighCeiling => _highCeiling;

	/// <summary>正在往固件写一串设置，还没写完。</summary>
	public static bool Writing => _writing;

	/// <summary>
	/// 自动调节现在设置的处理器功耗墙（W）。只在 Owned 为 true 时有意义：
	/// 那时是所选模式自己的功耗，固件不返回这个数。
	/// </summary>
	public static int PowerLimit
	{
		get
		{
			int step = Math.Clamp(_powerStep, 0, HighPowerSteps.Length - 1);
			return (_quiet ? Spl : HighPowerSteps[step]);
		}
	}

	/// <summary>自动调节切换了状态之后触发（在后台线程上）。</summary>
	public static event Action StateChanged;

	private static volatile bool _enabled;

	private static volatile bool _quiet;

	private static volatile bool _owned;

	private static int _pendingWrites;
	private static bool _writing => Volatile.Read(ref _pendingWrites) != 0;
	private static int _revision;
	private static int _monitorRevision;
	private static volatile bool _retryProfile;
	private static volatile bool _switchingMode;

	// 手动接管或重新启用后，旧一轮排队但尚未执行的自动写入作废。
	private static void PostAutomatic(Action action)
	{
		int revision = _monitorRevision;
		QueueWrite(() =>
		{
			if (_enabled && revision == Volatile.Read(ref _revision))
			{
				action();
			}
		});
	}

	// 取消、异常和超时都不能提前释放下一次恢复操作的写入标记。
	private static void QueueWrite(Action action, bool wait = false)
	{
		Interlocked.Increment(ref _pendingWrites);
		void Run()
		{
			try { action(); }
			finally { Interlocked.Decrement(ref _pendingWrites); }
		}
		if (wait) FirmwareQueue.RunAndWait(Run);
		else FirmwareQueue.Post(Run);
	}

	private static byte _highCeiling = CeilingHigh;

	/// <summary>放开状态下现在用的是 HighPowerSteps 的第几档。</summary>
	private static int _powerStep;

	private static long _powerCooldownUntilTicks;

	private static long _selfWriteUntilTicks;

	private static long _observeUntilTicks;

	private static Thread _thread;

	private static CancellationTokenSource _stop;

	private static int ReadOverride(string name, int fallback)
	{
		if (int.TryParse(Environment.GetEnvironmentVariable(name), out var result) && result >= 0)
		{
			return result;
		}
		return fallback;
	}

	/// <summary>刚才是不是自动调节自己往固件写了模式（固件会为这次写入报上来一次模式变化）。</summary>
	public static bool IsSelfWrite()
	{
		return DateTime.UtcNow.Ticks < Interlocked.Read(ref _selfWriteUntilTicks);
	}

	private static void MarkSelfWrite()
	{
		Interlocked.Exchange(ref _selfWriteUntilTicks, DateTime.UtcNow.AddSeconds(SelfWriteGraceSeconds).Ticks);
	}

	/// <summary>规则版本（改规则时改这里）。启动时写进日志，以后看记录时分得出是哪一版在跑。</summary>
	public const string RulesVersion = "2026-12-12.5";

	/// <summary>开始后台循环：一直在读传感器，自动调节打开着时才做切换。</summary>
	public static void Start()
	{
		if (_thread != null)
		{
			return;
		}
		_stop = new CancellationTokenSource();
		_thread = new Thread(MonitorLoop)
		{
			IsBackground = true,
			Name = "AutoTuning"
		};
		_thread.Start();
	}

	/// <summary>
	/// 打开自动调节。firstTime 为 true 时是程序启动：先观察一段时间再动
	/// （刚登录时各种程序一起启动，处理器会忙一阵，不值得为此放开功耗）。
	/// </summary>
	public static void Enable(bool firstTime)
	{
		Interlocked.Increment(ref _revision);
		Interlocked.Exchange(ref _observeUntilTicks, DateTime.UtcNow.AddSeconds(firstTime ? StartObserveSeconds : ToggleObserveSeconds).Ticks);
		_owned = false;
		_quiet = false;
		_enabled = true;
	}

	public static void Disable()
	{
		_enabled = false;
		Interlocked.Increment(ref _revision);
		_owned = false;
	}

	/// <summary>固件报上来一次模式变化：是自动调节自己写入引起的吗？不是的话就是用户手动切的模式。</summary>
	public static bool IsSelfTriggered(byte mode)
	{
		if (!_enabled)
		{
			return false;
		}
		if (_switchingMode)
		{
			return true;
		}
		return _owned && mode == (_quiet ? ModeQuiet : ModeHigh);
	}

	private static void MonitorLoop()
	{
		LogHelper.WriteLog("自动调节", $"规则版本 {RulesVersion}，低负载 {Spl} W，高负载起步 {HighSpl} W，温度墙 {HighWall} ℃，显卡温度限频或达到 {GpuTempUp} ℃ 时加转速，显卡占用 ≥ {GpuBusyPercent}% 且 ≥ {GpuBusyWatts} W 连续 {GpuBusySeconds} 秒放开");
		Queue<double> cpuLong = new Queue<double>();
		Queue<double> cpuShort = new Queue<double>();
		Queue<double> cpuBurst = new Queue<double>();
		Queue<double> gpuLong = new Queue<double>();
		Queue<double> gpuShort = new Queue<double>();
		DateTime lowSince = DateTime.MinValue;
		DateTime quietEnteredAt = DateTime.MinValue;
		DateTime lastValuesRefresh = DateTime.UtcNow;
		DateTime lastStateCheck = DateTime.UtcNow;
		DateTime lastReapply = DateTime.MinValue;
		DateTime lastCeilingChange = DateTime.MinValue;
		DateTime coolSince = DateTime.MinValue;
		int holdSeconds = FirstQuietHoldSeconds;
		int openHighSeconds = 0;
		int highStreak = 0;
		int gpuBusyStreak = 0;
		int hotReadings = 0;
		int hotHighReadings = 0;
		int busyStreak = 0;
		int parallelStreak = 0;
		int coolIdleStreak = 0;
		int powerIdleStreak = 0;
		int hotPowerReadings = 0;
		int headroom = 0;
		DateTime lastPowerChange = DateTime.MinValue;
		DateTime atMaxSince = DateTime.MinValue;
		bool heavyLoad = false;
		int gpuTemp = -1;
		DateTime calmSince = DateTime.MinValue;
		bool adopted = false;
		int tick = 0;
		_monitorRevision = Volatile.Read(ref _revision);
		DateTime previousSample = DateTime.MinValue;
		while (!_stop.Token.WaitHandle.WaitOne(1000))
		{
			tick++;
			try
			{
				Sensors.ReadProcessor(out var cpuLoad, out var _);
				// 每一拍都记一次时间，统计区间才是连续的 6 秒；读不到按未知处理，不影响其它判断
				int busyProcessors = -1;
				try
				{
					busyProcessors = Sensors.CountBusyProcessors(BusyProcessorPercent);
				}
				catch (Exception)
				{
					busyProcessors = -1;
				}
				double gpuWatts = Sensors.ReadGpuPower();
				// 单项读数缺失不等于低负载，仍需处理其余传感器和发布状态。
				bool cpuValid = double.IsFinite(cpuLoad) && cpuLoad >= 0;
				bool gpuValid = double.IsFinite(gpuWatts) && gpuWatts >= 0.0;
				int cpuTemp = Sensors.CpuTemperature;
				int freshTemperature = 0;
				if (tick % 2 == 0)
				{
					gpuTemp = Sensors.ReadGpuTemperature();
					if (WMIMethodServices.TryGetByte(WMIMethodName.CPUThermometer, out var temperature) && temperature > 0)
					{
						Sensors.CpuTemperature = temperature;
						cpuTemp = temperature;
						freshTemperature = temperature;
					}
				}
				// 交给 TrafficMonitor 的插件显示（只读一次风扇转速，不改任何设置）
				StatusShare.Publish(busyProcessors);
				DateTime utcNow = DateTime.UtcNow;
				int revision = Volatile.Read(ref _revision);
				bool sampleGap = previousSample != DateTime.MinValue &&
					(utcNow < previousSample || (utcNow - previousSample).TotalSeconds > 8);
				previousSample = utcNow;
				if (!_enabled || revision != _monitorRevision || sampleGap)
				{
					if (_monitorRevision != revision)
					{
						_monitorRevision = revision;
						_retryProfile = false;
						_powerCooldownUntilTicks = 0;
					}
					lastPowerChange = lastCeilingChange = lastReapply = DateTime.MinValue;
					gpuTemp = -1;
					gpuBusyStreak = 0;
					highStreak = 0;
					openHighSeconds = 0;
					lowSince = DateTime.MinValue;
					busyStreak = parallelStreak = coolIdleStreak = powerIdleStreak = hotReadings = hotHighReadings = hotPowerReadings = 0;
					coolSince = calmSince = atMaxSince = DateTime.MinValue;
					headroom = 0;
					heavyLoad = false;
					cpuLong.Clear();
					cpuShort.Clear();
					cpuBurst.Clear();
					gpuLong.Clear();
					gpuShort.Clear();
					adopted = false;
					holdSeconds = FirstQuietHoldSeconds;
					quietEnteredAt = DateTime.MinValue;
					continue;
				}
				if (!adopted)
				{
					if (_writing) continue;
					adopted = true;
					Adopt();
					continue;
				}
				// 跑满的处理器连续多久了、不满载连续多久了（安静状态或者没接管时不统计）
				if (!_quiet && _owned)
				{
					parallelStreak = busyProcessors >= ParallelProcessors ? parallelStreak + 1 : 0;
					busyStreak = ((busyProcessors >= BusyProcessorsUp) ? (busyStreak + 1) : 0);
					powerIdleStreak = ((busyProcessors >= 0 && busyProcessors <= BusyProcessorsDown) ? (powerIdleStreak + 1) : 0);
				}
				else
				{
					busyStreak = parallelStreak = 0;
					powerIdleStreak = 0;
				}
				bool multiCore = busyStreak >= BusyHoldSeconds || parallelStreak >= ParallelHoldSeconds;
				// 非重负载时不单凭处理器温度加速。
				// 少线程负载也可能达到 95 ℃。提高转速后温度即使不变，处理器吞吐量仍可能提高。
				// 为减少噪声，这类负载下只按显卡温度加转速。
				if (multiCore)
				{
					heavyLoad = true;
				}
				bool gpuBusySample = false;
				int gpuUsage = -1;
				if (!gpuValid || gpuWatts >= GpuBusyWatts)
				{
					gpuUsage = Sensors.ReadGpuUtilization();
					gpuBusySample = gpuUsage >= GpuBusyPercent;
				}
				gpuBusyStreak = gpuBusySample ? Math.Min(GpuBusySeconds, gpuBusyStreak + 1) : 0;
				bool gpuBusy = gpuBusyStreak >= GpuBusySeconds;
				// 放开状态：风扇上限按温度调整。温度每两秒才读一次，没有新读数的那一拍不动计数。
				// 全核实测发现过一个问题：没有新读数就清零的话，计数在 1 和 0 之间来回，
				// 永远到不了 3，上限从来不会往上加（处理器 97 ℃、风扇还是 3500 转）。
				if (!_quiet && _owned && !_writing)
				{
					if (tick % 2 == 0)
					{
						bool gpuKnown = gpuTemp > 0;
						bool thermal = Sensors.GpuThermallyLimited();
						int cpuUp = _powerStep == HighPowerSteps.Length - 1 ? HighTempUp : PowerHotCelsius;
						bool hot = thermal || (heavyLoad && freshTemperature >= cpuUp) || (gpuKnown && gpuTemp >= GpuTempUp);
						// 重负载期间加的转速要两个温度都降下来才减；只因为显卡加的转速只看显卡
						//（轻负载时处理器本来就常在 85 ℃ 以上，等它降温等不到）
						bool cool = !hot && gpuKnown && (heavyLoad
							? freshTemperature > 0 && cpuTemp < HighTempDown && gpuTemp < GpuTempDown
							: gpuTemp < GpuTempUp - GpuTempFallMargin);
						hotHighReadings = (hot ? (hotHighReadings + 1) : 0);
						coolSince = (cool ? ((coolSince == DateTime.MinValue) ? utcNow : coolSince) : DateTime.MinValue);
						double sinceChange = (utcNow - lastCeilingChange).TotalSeconds;
						// 温度连续偏高：往上加（升得快，保护机器）；两个温度都降下来一分钟以上：往下减（降得慢，避免来回跳）
						// 显卡轻度限频时给 4400 转一个稳定窗口。接近备用门槛或多核高温时不延迟。
						bool settling = !heavyLoad && _highCeiling == BusyCeiling && gpuKnown && gpuTemp < GpuTempUp - 1;
						int upInterval = settling ? FanSettleSeconds : CeilingUpIntervalSeconds;
						if (hotHighReadings >= HotHighReadings && _highCeiling < CeilingHighMax && sinceChange >= upInterval)
						{
							lastCeilingChange = utcNow;
							hotHighReadings = 0;
							coolSince = DateTime.MinValue;
							ChangeHighCeiling((byte)Math.Min(CeilingHighMax, _highCeiling + CeilingStep),
								$"处理器 {cpuTemp} ℃，显卡 {(gpuKnown ? gpuTemp.ToString() : "?")} ℃{(thermal ? "（温度限频）" : "")}，风扇上限提到");
						}
						else if (coolSince != DateTime.MinValue && (utcNow - coolSince).TotalSeconds >= (double)CoolSeconds && _highCeiling > CeilingHigh && sinceChange >= (double)CeilingDownIntervalSeconds)
						{
							lastCeilingChange = utcNow;
							hotHighReadings = 0;
							coolSince = DateTime.MinValue;
							ChangeHighCeiling((byte)Math.Max(CeilingHigh, _highCeiling - CeilingStep),
								$"处理器 {cpuTemp} ℃，显卡 {(gpuKnown ? gpuTemp.ToString() : "?")} ℃，降下来一分钟以上，风扇上限降到");
						}
					}
				}
				else
				{
					hotHighReadings = 0;
					coolSince = DateTime.MinValue;
				}
				// 放开状态：处理器的很多核持续跑满时，功耗墙逐档往上加。平时 55 W 是为了少发热、少转；
				// 真正用得上全核性能的时候（大型游戏、解压、编译）不能把处理器压住
				if (!_quiet && _owned)
				{
					if (tick % 2 == 0)
					{
						hotPowerReadings = ((freshTemperature >= PowerHotCelsius) ? (hotPowerReadings + 1) : 0);
						headroom = multiCore && _powerStep == HighPowerSteps.Length - 2 &&
							freshTemperature > 0 && freshTemperature < HighWall
							? Math.Min(headroom + 1, HeadroomReadings) : 0;
					}
					// 显卡负载下去（没有游戏的功耗了）并且处理器不满载，持续 60 秒：风扇上限直接回到 35，不等处理器凉下来。
					// 实测：游戏关闭后显卡功耗只剩 10–25 W，但桌面上处理器还有 20–30% 的负载、
					// 温度降不到 85 ℃ 以下，风扇在 5000 转上停了 2 分多钟才开始每分钟减 3
					// 退出 GpuTest 后数秒即低于 75 ℃，此时可从短均值下降开始计时，避免多等半分钟。
					bool gpuCool = gpuTemp > 0 && gpuTemp < GpuTempDown;
					bool graphicsCalm = gpuValid && !gpuBusySample && gpuTemp > 0 && gpuTemp < GpuTempUp - GpuTempFallMargin && gpuWatts < GpuWattsCalm && busyProcessors >= 0 && busyProcessors <= BusyProcessorsDown
						&& Average(gpuShort) < GpuWattsCalm && (gpuCool || Average(gpuLong) < GpuWattsCalm);
					// 两侧真正空闲且已降温时，先退回 55 W 和 3500 转。进入安静的防抖计时保持独立。
					bool coolIdle = graphicsCalm && gpuCool && cpuValid && cpuShort.Count == 6 && Average(cpuShort) < CpuQuiet
						&& cpuTemp > 0 && cpuTemp < 90 && (tick % 2 != 0 || freshTemperature > 0);
					coolIdleStreak = coolIdle ? coolIdleStreak + 1 : 0;
					bool cooled = coolIdleStreak >= CoolIdleSeconds && cpuLoad < CpuQuiet
						&& freshTemperature > 0 && freshTemperature < HighTempDown;
					calmSince = (graphicsCalm ? ((calmSince == DateTime.MinValue) ? utcNow : calmSince) : DateTime.MinValue);
					// 风扇上限在顶上待了多久。温度读数有十几秒的滞后：的全核实测里，
					// 风扇刚到顶时温度还在 97 ℃，这时退档是误判，之后 5 分钟都只有 65 W
					if (_highCeiling < CeilingHighMax)
					{
						atMaxSince = DateTime.MinValue;
					}
					else if (atMaxSince == DateTime.MinValue)
					{
						atMaxSince = utcNow;
					}
					if (!_writing)
					{
						double sincePowerChange = (utcNow - lastPowerChange).TotalSeconds;
						// 风扇在顶上待够 40 秒还持续 96 ℃ 以上，才认为散热真的跟不上，把功耗退一档
						if (hotPowerReadings >= HotHighReadings && _powerStep > 0 && atMaxSince != DateTime.MinValue && (utcNow - atMaxSince).TotalSeconds >= (double)FanAtMaxSeconds && sincePowerChange >= (double)PowerStepIntervalSeconds)
						{
							lastPowerChange = utcNow;
							hotPowerReadings = 0;
							_powerCooldownUntilTicks = utcNow.AddSeconds(PowerCooldownSeconds).Ticks;
							SetPowerStep(_powerStep - 1, "处理器温度持续在 " + PowerHotCelsius + " ℃ 以上（当前 " + cpuTemp + " ℃），散热跟不上，功耗墙退到");
						}
						else if (heavyLoad && (cooled || powerIdleStreak >= PowerIdleSeconds))
						{
							heavyLoad = false;
							lastPowerChange = utcNow;
							if (_powerStep > 0)
							{
								SetPowerStep(0, "处理器不再满载，功耗墙回到");
							}
							// 转速上限也直接回到基础值，不等处理器凉下来（它在这种负载下本来就不会低于 85 ℃）；
							// 显卡还热的时候留给按温度的规则慢慢降
							if (_highCeiling > CeilingHigh && gpuCool)
							{
								ChangeHighCeiling(CeilingHigh, "处理器不再满载，风扇上限回到");
							}
						}
						else if (!heavyLoad && _highCeiling > CeilingHigh && calmSince != DateTime.MinValue && (cooled || (utcNow - calmSince).TotalSeconds >= PowerIdleSeconds))
						{
							calmSince = DateTime.MinValue;
							ChangeHighCeiling(CeilingHigh, "显卡负载下去，风扇上限回到");
						}
						else if (multiCore && _highCeiling < BusyCeiling)
						{
							// 先把转速提上去，下一拍才开始加功耗（写上限的时候 _writing 为 true）。
							// 实测 65 W 在 3500 转时处理器就到 97 ℃，转速不先上去，加功耗只会撞温度墙
							ChangeHighCeiling(BusyCeiling, busyProcessors + " 个逻辑处理器持续跑满，风扇上限提到");
						}
						else if (multiCore && _powerStep < HighPowerSteps.Length - 1 &&
							(_powerStep < HighPowerSteps.Length - 2 || headroom >= HeadroomReadings) &&
							sincePowerChange >= PowerStepIntervalSeconds && utcNow.Ticks >= _powerCooldownUntilTicks)
						{
							lastPowerChange = utcNow;
							SetPowerStep(_powerStep + 1, busyProcessors + " 个逻辑处理器持续跑满，功耗墙提到");
						}
					}
				}
				else
				{
					hotPowerReadings = headroom = 0;
					atMaxSince = DateTime.MinValue;
					heavyLoad = false;
					coolIdleStreak = 0;
					calmSince = DateTime.MinValue;
				}
				if (cpuValid)
				{
					Push(cpuLong, cpuLoad, 45);
					Push(cpuShort, cpuLoad, 6);
					Push(cpuBurst, cpuLoad, 3);
				}
				else
				{
					cpuLong.Clear();
					cpuShort.Clear();
					cpuBurst.Clear();
				}
				if (gpuValid)
				{
					Push(gpuLong, gpuWatts, 45);
					Push(gpuShort, gpuWatts, 12);
				}
				else
				{
					gpuLong.Clear();
					gpuShort.Clear();
				}
				bool highNow = Average(cpuLong) > CpuHigh || Average(cpuShort) > CpuHighFast || Average(gpuShort) > GpuWattsHigh;
				// 桌面偶发的单次尖峰不重置整段等待。真正降档时再确认当前负载和温度。
				bool lowNow = cpuValid && gpuValid && !gpuBusySample && Average(cpuLong) < CpuQuiet
					&& Average(gpuLong) < GpuWattsQuiet && Average(cpuShort) < CpuQuiet + 5.0
					&& Average(gpuShort) < GpuWattsQuiet + 4.0;
				highStreak = (highNow ? (highStreak + 1) : 0);
				// 处理器温度同样每两秒读一次，只在有新读数时更新
				if (tick % 2 == 0)
				{
					hotReadings = ((freshTemperature >= HotCelsius) ? (hotReadings + 1) : 0);
				}
				// 处理器一下子基本跑满（3 秒均值很高）或者显卡功耗猛涨，不用等，立刻放开；
				// 一般的负载升高要持续 3 秒才放开，避免一闪而过的忙一下也把风扇带起来
				bool highDemand = (!cpuValid && busyProcessors >= BusyProcessorsUp) || Average(cpuBurst) > CpuBurst || gpuWatts > GpuWattsSpike || highStreak >= HighHoldSeconds || gpuBusy;
				string numbers = $"处理器 {Average(cpuLong):F0}%，显卡 {Average(gpuLong):F0} W";
				if (gpuBusy)
				{
					numbers += $"，显卡持续忙碌 {gpuUsage}%、当前 {gpuWatts:F1} W";
				}
				// 放开状态下累计的高负载时间：用来区分“短促的一下”和“持续的重负载”
				// 低负载计时期间保留本轮累计值，否则长负载也总是走 45 秒的短负载分支。
				if (_quiet)
				{
					openHighSeconds = 0;
				}
				else if (openHighSeconds < SustainedLoadSeconds && (cpuLoad > CpuHigh || gpuWatts > GpuWattsHigh || gpuBusy))
				{
					openHighSeconds++;
				}
				if (!_writing)
				{
					// 观察期（刚启动或者刚打开自动调节）只推迟“进入安静”；从安静放开不受影响，
					// 否则刚启动就开游戏的话处理器会被限制一小段时间
					bool observed = utcNow.Ticks >= Interlocked.Read(ref _observeUntilTicks);
					bool hotExit = _quiet && !highDemand && (hotReadings >= HotReadings || gpuTemp >= GpuTempUp);
					if ((highDemand || hotExit) && _quiet)
					{
						// 防止风扇一阵一阵：安静状态没维持到 10 分钟就又得放开，下一次要等更久才回到安静
						if (quietEnteredAt != DateTime.MinValue && (utcNow - quietEnteredAt).TotalSeconds < (double)StableQuietSeconds)
						{
							holdSeconds = Math.Min(holdSeconds * 2, MaxHoldSeconds);
						}
						else
						{
							holdSeconds = QuietHoldSeconds;
						}
						lowSince = DateTime.MinValue;
						ApplyHigh(hotExit ? ($"温度高（处理器 {cpuTemp} ℃，显卡 {gpuTemp} ℃）") : ("负载升高（" + numbers + "）"));
					}
					else if (highDemand && _owned)
					{
						lowSince = DateTime.MinValue;
					}
					else if (highDemand)
					{
						// 还没接管当前状态（刚启动）：观察期过后负载仍然高，就按放开状态接管
						lowSince = DateTime.MinValue;
						if (observed)
						{
							ApplyHigh("负载升高（" + numbers + "）");
						}
					}
					else if (_quiet)
					{
						if (IsSelfWrite())
						{
							continue;
						}
						// 安静状态下每 10 分钟把功耗墙重写一次：固件在某些情况下会把这些数值清掉
						// （读不出来），重写一遍没有副作用
						if ((utcNow - lastValuesRefresh).TotalSeconds >= (double)ValuesRefreshSeconds)
						{
							lastValuesRefresh = utcNow;
							RefreshQuietValues();
						}
					}
					else if (!observed)
					{
						lowSince = DateTime.MinValue;
					}
					else if (!lowNow)
					{
						lowSince = DateTime.MinValue;
					}
					else if (lowSince == DateTime.MinValue)
					{
						lowSince = utcNow;
					}
					else
					{
						// 短促的一下负载（放开期间高负载不到 20 秒）只等 45 秒就回到安静，持续的重负载之后要等满等待时间
						int requiredSeconds = ((openHighSeconds < SustainedLoadSeconds) ? Math.Min(holdSeconds, ShortBurstHoldSeconds) : holdSeconds);
						if ((utcNow - lowSince).TotalSeconds >= requiredSeconds && cpuLoad < CpuQuiet + 5.0
							&& gpuWatts < GpuWattsQuiet + 4.0 && freshTemperature > 0 && freshTemperature < HotCelsius
							&& gpuTemp > 0 && gpuTemp < GpuTempUp - GpuTempFallMargin)
						{
							ApplyQuiet("持续低负载（" + numbers + "）");
							quietEnteredAt = utcNow;
						}
					}
				}
				// 核对固件状态：和目标不一致（被别的程序或快捷键改过）就重新应用一次，两次之间至少隔 30 秒
				if (_writing || IsSelfWrite() || (utcNow - lastStateCheck).TotalSeconds < (double)StateCheckSeconds || (utcNow - lastReapply).TotalSeconds < (double)ReapplyIntervalSeconds)
				{
					continue;
				}
				lastStateCheck = utcNow;
				if (ReadState(out var mode, out var custom, out var ceiling))
				{
					bool isQuiet = mode == ModeQuiet && custom == PowerOpen && ceiling == CeilingQuiet;
					bool isHigh = mode == ModeHigh && custom == PowerOpen && ceiling == _highCeiling;
					if (isQuiet || isHigh)
					{
						_owned = true;
					}
					if (_owned && (_retryProfile || !(_quiet ? isQuiet : isHigh)))
					{
						lastReapply = utcNow;
						string text = _retryProfile ? "上次写入失败，重新应用" : "状态被改过（模式 " + mode + "，自定义功耗 " + custom + "，风扇上限 " + ceiling + "），重新应用";
						_retryProfile = false;
						if (_quiet)
						{
							ApplyQuiet(text);
						}
						else
						{
							ApplyHigh(text, preserveCooling: true);
						}
					}
				}
			}
			catch (Exception ex)
			{
				LogHelper.WriteLog("AutoTuning", ex);
			}
		}
	}

	private static void Push(Queue<double> queue, double value, int limit)
	{
		queue.Enqueue(value);
		while (queue.Count > limit)
		{
			queue.Dequeue();
		}
	}

	private static double Average(Queue<double> queue)
	{
		if (queue.Count == 0)
		{
			return 0.0;
		}
		double num = 0.0;
		foreach (double item in queue)
		{
			num += item;
		}
		return num / (double)queue.Count;
	}

	private static bool ReadState(out byte mode, out byte custom, out byte ceiling)
	{
		bool flag = WMIMethodServices.TryGetByte(WMIMethodName.SystemPerMode, out mode);
		bool flag2 = WMIMethodServices.TryGetByte(WMIMethodName.CPUPower, out custom);
		bool flag3 = WMIMethodServices.TryGetByte(WMIMethodName.MaxFanSpeed, out ceiling);
		return flag && flag2 && flag3;
	}

	/// <summary>启动时看一眼现状：已经处在自动调节的两个状态之一，就直接接手，不再折腾风扇。</summary>
	private static void Adopt()
	{
		if (!ReadState(out var mode, out var custom, out var ceiling) || custom != PowerOpen)
		{
			return;
		}
		if (mode == ModeQuiet)
		{
			_quiet = true;
			_owned = true;
			PostAutomatic(delegate
			{
				MarkSelfWrite();
				WritePower(PowerSpl, Spl);
				WritePower(PowerSppt, Spl);
				WritePower(PowerWall, Wall);
				if (ceiling != CeilingQuiet)
				{
					Thread.Sleep(1000);
					WriteCeiling(CeilingQuiet);
				}
				LogHelper.WriteLog("自动调节", "启动时接手现有的安静状态，功耗墙重新写成 " + Spl + " W");
			});
		}
		else
		{
			if (mode != ModeHigh)
			{
				return;
			}
			_quiet = false;
			_owned = true;
			_highCeiling = (byte)((ceiling >= CeilingHigh && ceiling <= CeilingHighMax) ? ceiling : CeilingHigh);
			_powerStep = 0;
			_powerCooldownUntilTicks = 0L;
			PostAutomatic(delegate
			{
				MarkSelfWrite();
				WritePower(PowerSpl, HighSpl);
				WritePower(PowerSppt, HighSpl);
				WritePower(PowerWall, HighWall);
				if (ceiling != _highCeiling)
				{
					Thread.Sleep(1000);
					WriteCeiling(_highCeiling);
				}
				LogHelper.WriteLog("自动调节", "启动时接手现有的放开状态，功耗墙重新写成 " + HighSpl + " W，风扇上限 " + _highCeiling);
			});
		}
		StateChanged?.Invoke();
	}

	/// <summary>安静状态下把功耗墙和温度墙重写一遍（不改模式和风扇上限）。</summary>
	private static void RefreshQuietValues()
	{
		PostAutomatic(delegate
		{
			MarkSelfWrite();
			WritePower(PowerSpl, Spl);
			WritePower(PowerSppt, Spl);
			WritePower(PowerWall, Wall);
		});
	}

	private static void ChangeHighCeiling(byte ceiling, string why)
	{
		_highCeiling = ceiling;
		PostAutomatic(delegate
		{
			MarkSelfWrite();
			WriteCeiling(ceiling);
			Thread.Sleep(500);
			MarkSelfWrite();
			LogHelper.WriteLog("自动调节", why + " " + ceiling);
		});
		StateChanged?.Invoke();
	}

	/// <summary>改放开状态的处理器功耗墙（只改数值，不动模式：写模式会把这些数值清掉）。</summary>
	private static void SetPowerStep(int step, string why)
	{
		_powerStep = step;
		byte watts = HighPowerSteps[step];
		PostAutomatic(delegate
		{
			MarkSelfWrite();
			WritePower(PowerSpl, watts);
			WritePower(PowerSppt, watts);
			LogHelper.WriteLog("自动调节", why + " " + watts + " W");
		});
	}

	private static void ApplyQuiet(string why)
	{
		_quiet = true;
		_owned = true;
		_powerStep = 0;
		PostAutomatic(delegate
		{
			try
			{
				_switchingMode = true;
				MarkSelfWrite();
				WritePower(PowerOpen, 0);
				Thread.Sleep(1000);
				WriteMode(ModeQuiet);
				Thread.Sleep(1000);
				WritePower(PowerSpl, Spl);
				WritePower(PowerSppt, Spl);
				WritePower(PowerWall, Wall);
				Thread.Sleep(1000);
				WriteCeiling(CeilingQuiet);
				Thread.Sleep(500);
				MarkSelfWrite();
				LogResult("安静：" + why);
			}
			finally
			{
				_switchingMode = false;
			}
		});
		StateChanged?.Invoke();
	}

	private static void ApplyHigh(string why, bool preserveCooling = false)
	{
		_quiet = false;
		_owned = true;
		if (!preserveCooling) _highCeiling = CeilingHigh;
		_powerStep = 0;
		_powerCooldownUntilTicks = 0L;
		PostAutomatic(delegate
		{
			try
			{
				_switchingMode = true;
				MarkSelfWrite();
				// 自定义功耗没开才打开（打开会让固件先切到狂飙模式）；从安静状态过来时它已经开着
				if (!WMIMethodServices.TryGetByte(WMIMethodName.CPUPower, out var custom) || custom != PowerOpen)
				{
					WritePower(PowerOpen, 0);
					Thread.Sleep(1000);
				}
				// 顺序关键：写模式会清掉自定义功耗的数值，所以数值在模式之后写
				WriteMode(ModeHigh);
				Thread.Sleep(1000);
				WritePower(PowerSpl, HighSpl);
				WritePower(PowerSppt, HighSpl);
				WritePower(PowerWall, HighWall);
				Thread.Sleep(1000);
				WriteCeiling(_highCeiling);
				Thread.Sleep(500);
				MarkSelfWrite();
				LogResult("放开：" + why);
			}
			finally
			{
				_switchingMode = false;
			}
		});
		StateChanged?.Invoke();
	}

	/// <summary>
	/// 把机器恢复成某个模式的本来状态：关闭自定义功耗，风扇上限用这个模式原来保存的值。
	/// 只有当前状态是自动调节设置的时才需要：调用方先记下 Owned，再关掉自动，再调用这里。
	/// 所有恢复都排队，direct 为 true 时等待队列执行完成（退出和出错收尾）。
	/// </summary>
	public static void RestoreStandard(byte mode, byte ceiling, bool direct)
	{
		_quiet = false;
		_owned = false;
		_powerStep = 0;
		Action action = delegate
		{
			MarkSelfWrite();
			bool customOpen = WMIMethodServices.TryGetByte(WMIMethodName.CPUPower, out var custom) && custom == PowerOpen;
			if (customOpen)
			{
				WritePower(PowerClose, 0);
				Thread.Sleep(1500);
			}
			if (customOpen || !WMIMethodServices.TryGetByte(WMIMethodName.SystemPerMode, out var current) || current != mode)
			{
				WriteMode(mode);
				Thread.Sleep(2000);
			}
			if (!WMIMethodServices.TryGetByte(WMIMethodName.MaxFanSpeed, out var ceilingNow) || ceilingNow != ceiling)
			{
				WriteCeiling(ceiling);
			}
			MarkSelfWrite();
			LogResult("已关闭，恢复目标为模式 " + mode + "、风扇上限 " + ceiling);
		};
		QueueWrite(action, direct);
	}

	private static void LogResult(string what)
	{
		string text;
		if (ReadState(out var mode, out var custom, out var ceiling))
		{
			text = $"现在 模式 {mode}，自定义功耗 {custom}，风扇上限 {ceiling}";
		}
		else
		{
			text = "读不到当前状态";
		}
		LogHelper.WriteLog("自动调节", what + "。" + text);
	}

	private static void CheckWrite(bool success, string field)
	{
		if (!success)
		{
			_retryProfile = true;
			LogHelper.WriteLog("自动调节", field + " 固件写入失败，当前设置未确认");
		}
	}

	private static void WriteMode(byte mode)
	{
		CheckWrite(WMIMethodServices.SetValue(WMIMethodName.SystemPerMode, mode), "SystemPerMode");
	}

	private static void WriteCeiling(byte ceiling)
	{
		CheckWrite(WMIMethodServices.SetValue(WMIMethodName.MaxFanSpeed, ceiling), "MaxFanSpeed");
	}

	private static void WritePower(byte subFunction, byte value)
	{
		CheckWrite(WMIMethodServices.SetValue(WMIMethodName.CPUPower, new byte[2] { subFunction, value }), "CPUPower");
	}
}
