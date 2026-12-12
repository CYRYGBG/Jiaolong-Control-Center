using System;
using System.IO.MemoryMappedFiles;
using BLD.WMIOperation;
using GamingControlCenter.Provider;

namespace GamingControlCenter;

/// <summary>
/// 把当前读数交给别的程序显示（TrafficMonitor 的“蛟龙风扇”插件）。
/// 一块 48 字节的共享内存，每秒写一次；布局必须和插件里的 status.h 一致。
/// 只读固件，不写任何设置。
/// </summary>
public static class StatusShare
{
	public const string MappingName = "Local\\JiaolongControlCenterStatus";

	/// <summary>状态：不是自动调节在管固件（手动模式，或者刚打开还没接管）。</summary>
	public const int StateUnknown = 0;

	/// <summary>状态：安静状态。</summary>
	public const int StateQuiet = 1;

	/// <summary>状态：放开状态。</summary>
	public const int StateHigh = 2;

	private const uint Magic = 0x4A4C3031u;

	private const uint Version = 1u;

	private const int Size = 48;

	private static MemoryMappedFile _mapping;

	private static MemoryMappedViewAccessor _view;

	private static readonly object SyncRoot = new object();

	/// <summary>出过错之后，到这个时间为止不再写（每秒重试一次没有意义）。</summary>
	private static long _retryAfterTicks;

	private static long _lastErrorLogTicks;

	private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(60.0);

	private static readonly TimeSpan ErrorLogInterval = TimeSpan.FromMinutes(10.0);

	/// <summary>
	/// 写一次当前读数。任何一步出错都不影响自动调节本身：出错后 1 分钟内不再写，
	/// 下次再试；日志 10 分钟最多记一条。
	/// </summary>
	public static void Publish(int busyProcessors)
	{
		try
		{
			lock (SyncRoot)
			{
				if (DateTime.UtcNow.Ticks < _retryAfterTicks)
				{
					return;
				}
				if (_view == null)
				{
					_mapping = MemoryMappedFile.CreateOrOpen(MappingName, 4096u, MemoryMappedFileAccess.ReadWrite);
					_view = _mapping.CreateViewAccessor(0L, Size, MemoryMappedFileAccess.ReadWrite);
					_view.Write(0u, Magic);
					_view.Write(4u, (uint)Size);
					_view.Write(8u, Version);
					_view.Write(12u, 0u);
				}
				// 功能 13：[4..5] 处理器风扇，[6..7] 显卡风扇。读不到时是 (-1, -1)
				Tuple<int, int> fan = WMIMethodServices.GetValue<Tuple<int, int>>(WMIMethodName.CPUGPUFanSpeed);
				bool owned = AutoTuning.Owned && AutoTuning.Enabled;
				_view.Write(24, fan.Item1);
				_view.Write(28, fan.Item2);
				_view.Write(32, (owned ? AutoTuning.PowerLimit : 0));
				_view.Write(36, (!owned ? StateUnknown : (AutoTuning.Quiet ? StateQuiet : StateHigh)));
				_view.Write(40, (owned ? busyProcessors : -1));
				_view.Write(44, 0);
				// 最后写更新时间：读的一方以它为准，知道上面这些数是同一拍的
				_view.Write(16, DateTime.UtcNow.ToFileTimeUtc());
			}
		}
		catch (Exception ex)
		{
			// 下一次从头来：重新建共享内存、重写文件头
			lock (SyncRoot)
			{
				_view?.Dispose();
				_mapping?.Dispose();
				_view = null;
				_mapping = null;
			}
			_retryAfterTicks = DateTime.UtcNow.Add(RetryDelay).Ticks;
			if (DateTime.UtcNow.Ticks - _lastErrorLogTicks >= ErrorLogInterval.Ticks)
			{
				_lastErrorLogTicks = DateTime.UtcNow.Ticks;
				LogHelper.WriteLog("状态发布", ex);
			}
		}
	}
}
