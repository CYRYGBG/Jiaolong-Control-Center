using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using GamingControlCenter.Provider;

namespace GamingControlCenter;

/// <summary>
/// 所有写固件的操作在这里排成一队，按先后顺序在一个后台线程里执行。
/// 官方原版是每写一次就开一个任务，几个任务同时跑时先后顺序没有保证
/// （例如刚切好的模式还没生效，风扇上限就又被另一次写入覆盖）。自动调节的写入也走这条队，
/// 所以手动操作和自动调节不会互相穿插。
/// 注意：排进来的操作不能同步等待界面线程，否则会卡死。
/// </summary>
public static class FirmwareQueue
{
	private static readonly BlockingCollection<Action> Queue = new BlockingCollection<Action>();
	private static readonly Thread Worker;

	static FirmwareQueue()
	{
		Worker = new Thread(Loop)
		{
			IsBackground = true,
			Name = "FirmwareQueue"
		};
		Worker.Start();
	}

	// 退出时恢复必须排在已经启动的写操作之后。所有队列回调都不得等待 UI。
	public static void RunAndWait(Action action)
	{
		if (Thread.CurrentThread == Worker)
		{
			action();
			return;
		}
		var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		Post(() =>
		{
			try { action(); }
			finally { done.TrySetResult(true); }
		});
		if (!done.Task.Wait(TimeSpan.FromSeconds(15)))
		{
			LogHelper.WriteLog("FirmwareQueue", "退出等待固件队列超时，无法确认恢复结果");
		}
	}

	public static void Post(Action action)
	{
		Queue.Add(delegate
		{
			try
			{
				action();
			}
			catch (Exception ex)
			{
				LogHelper.WriteLog("FirmwareQueue", ex);
			}
		});
	}

	private static void Loop()
	{
		foreach (Action item in Queue.GetConsumingEnumerable())
		{
			item();
		}
	}
}
