using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace GamingControlCenter;

/// <summary>
/// 处理器和显卡的实时读数。界面上的曲线和自动调节共用这一份数据。
/// </summary>
public static class Sensors
{
	// 性能计数器（PDH，用英文名字，任何语言的系统都能找到）。官方原版每次刷新都启动一个
	// PowerShell 进程去读，又慢又重，这里改成直接读。
	private const uint PdhFmtDouble = 0x200u;

	[DllImport("pdh.dll", CharSet = CharSet.Unicode)]
	private static extern int PdhOpenQueryW(IntPtr dataSource, IntPtr userData, out IntPtr query);

	[DllImport("pdh.dll", CharSet = CharSet.Unicode)]
	private static extern int PdhAddEnglishCounterW(IntPtr query, string path, IntPtr userData, out IntPtr counter);

	[DllImport("pdh.dll")]
	private static extern int PdhCollectQueryData(IntPtr query);

	[DllImport("pdh.dll")]
	private static extern int PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, ref PdhCounterValue value);

	// PDH_FMT_COUNTERVALUE：4 个字节的状态 + 4 个字节的对齐 + 8 个字节的数值（联合体）。
	// 数值固定在第 8 个字节处，必须按这个布局读，否则读到的永远是 0。
	[StructLayout(LayoutKind.Explicit, Size = 16)]
	private struct PdhCounterValue
	{
		[FieldOffset(0)]
		public uint Status;

		[FieldOffset(8)]
		public double Double;
	}

	// 显卡功耗（NVML）
	[DllImport("nvml.dll")]
	private static extern int nvmlInit();

	[DllImport("nvml.dll")]
	private static extern int nvmlDeviceGetHandleByIndex(uint index, out IntPtr device);

	[DllImport("nvml.dll")]
	private static extern int nvmlDeviceGetPowerUsage(IntPtr device, out int milliwatts);

	[StructLayout(LayoutKind.Sequential)]
	private struct NvmlUtilization
	{
		public uint Gpu;
		public uint Memory;
	}

	[DllImport("nvml.dll")]
	private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization utilization);

	private static bool _utilizationUnavailable;

	[DllImport("nvml.dll")]
	private static extern int nvmlDeviceGetCurrentClocksEventReasons(IntPtr device, out ulong reasons);

	// nvml.h: SwThermalSlowdown / HwThermalSlowdown。功耗限制 0x04 和供电限制 0x80 不算过热。
	private const ulong ThermalReasons = 0x20UL | 0x40UL;
	private static bool _eventReasonsUnavailable;

	[DllImport("nvml.dll")]
	private static extern int nvmlDeviceGetTemperature(IntPtr device, int sensorType, out uint degrees);

	[DllImport("nvml.dll")]
	private static extern int nvmlDeviceGetTemperatureThreshold(IntPtr device, int thresholdType, out uint degrees);

	// 每个逻辑处理器的忙碌时间（ntdll 的系统信息，任务管理器用的也是这份数据）
	[DllImport("ntdll.dll")]
	private static extern int NtQuerySystemInformation(int informationClass, IntPtr information, int length, out int returnLength);

	// SYSTEM_PROCESSOR_INFORMATION 里用到的 3 个 64 位时间：空闲、内核（含空闲）、用户。
	// 每条的大小随 Windows 版本变：旧的是 40 字节，部分系统是 48 字节，后面还有别的字段。
	// 缓冲区长度必须是每条大小的整数倍，否则系统返回“长度不符”（实测 1000、3520 字节都失败，1152、1200、1920 字节成功）。
	// 所以缓冲区取 240（40 和 48 的最小公倍数）的整数倍，每条多大按系统返回的长度算。
	[StructLayout(LayoutKind.Sequential)]
	private struct ProcessorTimes
	{
		public long IdleTime;

		public long KernelTime;

		public long UserTime;
	}

	private const int ProcessorPerformanceInformation = 8;

	private const int ProcessorEntryMultiple = 240;

	private const int BusyWindowSeconds = 6;

	/// <summary>处理器的基准频率（MHz）：% Processor Performance × 它 = 真实频率。</summary>
	public const double BaseMegahertz = 3001.0;

	private static readonly Queue<ProcessorTimes[]> _processorHistory = new Queue<ProcessorTimes[]>();

	private static readonly object SyncRoot = new object();

	private static IntPtr _pdhQuery;

	private static IntPtr _cpuLoadCounter;

	private static IntPtr _cpuPerfCounter;

	private static IntPtr _gpuDevice;

	private static bool _gpuReady;

	private static volatile int _cpuTemperature = -1;
	private static long _lastProcessorSample = -1;
	private static double _load = double.NaN;
	private static double _frequency = double.NaN;

	/// <summary>最近一次读到的处理器温度（℃），还没读到时是 -1。</summary>
	public static int CpuTemperature
	{
		get
		{
			return _cpuTemperature;
		}
		set
		{
			_cpuTemperature = value;
		}
	}

	static Sensors()
	{
		IntPtr query = IntPtr.Zero;
		IntPtr loadCounter = IntPtr.Zero;
		IntPtr perfCounter = IntPtr.Zero;
		if (PdhOpenQueryW(IntPtr.Zero, IntPtr.Zero, out query) == 0
			&& PdhAddEnglishCounterW(query, @"\Processor Information(_Total)\% Processor Time", IntPtr.Zero, out loadCounter) == 0
			&& PdhAddEnglishCounterW(query, @"\Processor Information(_Total)\% Processor Performance", IntPtr.Zero, out perfCounter) == 0)
		{
			_pdhQuery = query;
			_cpuLoadCounter = loadCounter;
			_cpuPerfCounter = perfCounter;
			PdhCollectQueryData(query);
		}
		try
		{
			_gpuReady = nvmlInit() == 0 && nvmlDeviceGetHandleByIndex(0u, out _gpuDevice) == 0;
			// 1 = NVML slowdown 阈值。本机为 91 ℃，驱动在更低温度也可能主动限频。
			if (_gpuReady && nvmlDeviceGetTemperatureThreshold(_gpuDevice, 1, out uint slowdown) == 0)
			{
				GpuSlowdownCelsius = (int)slowdown;
			}
		}
		catch (Exception)
		{
			_gpuReady = false;
		}
	}

	/// <summary>显卡的 NVML slowdown 阈值（℃），读不到时是 0。</summary>
	public static int GpuSlowdownCelsius
	{
		get;
		private set;
	}

	private static double ReadCounter(IntPtr counter)
	{
		PdhCounterValue value = default(PdhCounterValue);
		// 状态 0 = 数据有效，1 = 有新数据；刚打开查询时第一次采样还没有“速率”，读不出数
		if (counter == IntPtr.Zero || PdhGetFormattedCounterValue(counter, PdhFmtDouble, IntPtr.Zero, ref value) != 0 || value.Status > 1)
		{
			return double.NaN;
		}
		return value.Double;
	}

	/// <summary>
	/// 处理器占用率（%）和真实频率（GHz = 性能计数器百分比 × 基准频率）。
	/// 还没有有效采样时是 NaN。
	/// 同一个查询不能在两个线程里同时采样，所以整个读取过程加锁。
	/// </summary>
	public static void ReadProcessor(out double loadPercent, out double gigahertz)
	{
		lock (SyncRoot)
		{
			// 界面和调节线程可能只相差几毫秒。太短的 PDH 采样窗口会制造假尖峰。
			long now = Environment.TickCount64;
			if (_lastProcessorSample < 0 || now - _lastProcessorSample >= 750)
			{
				_lastProcessorSample = now;
				bool ok = _pdhQuery != IntPtr.Zero && PdhCollectQueryData(_pdhQuery) == 0;
				_load = ok ? Math.Clamp(ReadCounter(_cpuLoadCounter), 0.0, 100.0) : double.NaN;
				_frequency = ok ? ReadCounter(_cpuPerfCounter) * BaseMegahertz / 100000.0 : double.NaN;
			}
			loadPercent = _load;
			gigahertz = _frequency;
		}
	}

	/// <summary>
	/// 最近 6 秒里占用率不低于 busyPercent 的逻辑处理器个数（每次调用记一次时间，所以每秒调用一次时
	/// 统计区间就是 6 秒）。用来判断“处理器的很多核都跑满了”：这时功耗墙才会压住性能。
	/// 采样还不够 6 秒或者读不到时返回 -1。
	/// </summary>
	public static int CountBusyProcessors(double busyPercent)
	{
		int count = Environment.ProcessorCount;
		int size = ((count * 48 + ProcessorEntryMultiple - 1) / ProcessorEntryMultiple + 1) * ProcessorEntryMultiple;
		IntPtr buffer = Marshal.AllocHGlobal(size);
		ProcessorTimes[] now = null;
		try
		{
			if (NtQuerySystemInformation(ProcessorPerformanceInformation, buffer, size, out int used) == 0 && (used == count * 48 || used == count * 40))
			{
				int entrySize = used / count;
				now = new ProcessorTimes[count];
				for (int i = 0; i < count; i++)
				{
					now[i] = new ProcessorTimes
					{
						IdleTime = Marshal.ReadInt64(buffer, i * entrySize),
						KernelTime = Marshal.ReadInt64(buffer, i * entrySize + 8),
						UserTime = Marshal.ReadInt64(buffer, i * entrySize + 16)
					};
				}
			}
		}
		finally
		{
			Marshal.FreeHGlobal(buffer);
		}
		if (now == null)
		{
			return -1;
		}
		lock (SyncRoot)
		{
			_processorHistory.Enqueue(now);
			while (_processorHistory.Count > BusyWindowSeconds + 1)
			{
				_processorHistory.Dequeue();
			}
			if (_processorHistory.Count < BusyWindowSeconds + 1)
			{
				return -1;
			}
			ProcessorTimes[] oldest = _processorHistory.Peek();
			int busy = 0;
			for (int i = 0; i < count; i++)
			{
				long idle = now[i].IdleTime - oldest[i].IdleTime;
				long total = (now[i].KernelTime - oldest[i].KernelTime) + (now[i].UserTime - oldest[i].UserTime);
				if (total > 0 && idle >= 0 && (double)(total - idle) / (double)total * 100.0 >= busyPercent)
				{
					busy++;
				}
			}
			return busy;
		}
	}

	/// <summary>显卡功耗（W）。读不到时返回 -1。</summary>
	public static double ReadGpuPower()
	{
		if (!_gpuReady)
		{
			return -1.0;
		}
		lock (SyncRoot)
		{
			int milliwatts = 0;
			if (nvmlDeviceGetPowerUsage(_gpuDevice, out milliwatts) != 0)
			{
				return -1.0;
			}
			return (double)milliwatts / 1000.0;
		}
	}

	/// <summary>GPU 忙碌时间占比。旧驱动不支持时仍可按功耗调节。</summary>
	public static int ReadGpuUtilization()
	{
		if (!_gpuReady || _utilizationUnavailable)
		{
			return -1;
		}
		lock (SyncRoot)
		{
			try
			{
				if (nvmlDeviceGetUtilizationRates(_gpuDevice, out var rates) == 0 && rates.Gpu <= 100)
				{
					return (int)rates.Gpu;
				}
			}
			catch (EntryPointNotFoundException)
			{
				_utilizationUnavailable = true;
			}
			return -1;
		}
	}

	/// <summary>仅报告驱动明确标记的温度限频。接口不可用时仍按温度调节。</summary>
	public static bool GpuThermallyLimited()
	{
		if (!_gpuReady || _eventReasonsUnavailable)
		{
			return false;
		}
		lock (SyncRoot)
		{
			try
			{
				return nvmlDeviceGetCurrentClocksEventReasons(_gpuDevice, out ulong reasons) == 0
					&& (reasons & ThermalReasons) != 0;
			}
			catch (EntryPointNotFoundException)
			{
				_eventReasonsUnavailable = true;
				return false;
			}
		}
	}

	/// <summary>显卡温度（℃）。读不到时返回 -1。</summary>
	public static int ReadGpuTemperature()
	{
		if (!_gpuReady)
		{
			return -1;
		}
		lock (SyncRoot)
		{
			uint degrees = 0u;
			if (nvmlDeviceGetTemperature(_gpuDevice, 0, out degrees) != 0)
			{
				return -1;
			}
			return (int)degrees;
		}
	}
}
