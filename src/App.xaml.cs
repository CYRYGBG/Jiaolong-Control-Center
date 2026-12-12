using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace GamingControlCenter;

public partial class App : Application
{
	private const string InstanceMutexName = "JiaolongGameControlCenter.Instance";

	private const string ShowWindowEventName = "JiaolongGameControlCenter.ShowWindow";

	private const string ExitEventName = "JiaolongGameControlCenter.Exit";

	private Mutex _instanceMutex;

	/// <summary>带 --minimized 启动（开机自启）：不显示窗口，直接收到任务栏右下角。</summary>
	public static bool StartMinimized
	{
		get;
		private set;
	}

	/// <summary>程序意外出错要退出时做的收尾（主窗口启动后设置）。</summary>
	public static Action EmergencyCleanup
	{
		get;
		set;
	}

	public App()
	{
		// 程序出任何未处理的异常都先写进 ErrorLog。
		DispatcherUnhandledException += App_DispatcherUnhandledException;
		AppDomain.CurrentDomain.UnhandledException += App_UnhandledException;
		TaskScheduler.UnobservedTaskException += App_UnobservedTaskException;
	}

	protected override void OnStartup(StartupEventArgs e)
	{
		bool exitRequest = HasArgument(e.Args, "--exit");
		_instanceMutex = new Mutex(true, InstanceMutexName, out var createdNew);
		if (!createdNew)
		{
			// 已经有一个控制中心在运行（多半是收在任务栏右下角）。两个同时运行会互相改风扇和功耗设置，
			// 所以这一个只给先运行的那个发个请求就退出：默认是“把窗口显示出来”，带 --exit 是“退出”。
			using (EventWaitHandle eventWaitHandle = new EventWaitHandle(false, EventResetMode.AutoReset, exitRequest ? ExitEventName : ShowWindowEventName))
			{
				eventWaitHandle.Set();
			}
			// 这个进程里什么都还没启动，直接结束最干净。
			// 实测：原来写的是“StartupUri = null 再 Shutdown”，WPF 不接受把 StartupUri 设成 null，
			// 会抛异常，后面的退出执行不到，第二次启动的进程就一直留着不退出。
			Environment.Exit(0);
			return;
		}
		if (exitRequest)
		{
			// 没有正在运行的控制中心，没什么可退出的
			Environment.Exit(0);
			return;
		}
		if (!HardwareGate.Supported())
		{
			MessageBox.Show("无法确认设备兼容性，已停止启动。请使用配套安装器恢复原版。", "蛟龙游戏控制中心增强版");
			Environment.Exit(2);
			return;
		}
		StartMinimized = HasArgument(e.Args, "--minimized");
		// 登录任务默认的优先级是 7，程序因此以“低于正常”的优先级运行：处理器被占满时（全核的负载、
		// 重游戏）它几乎分不到处理器时间。实测：负载来了 20 秒才放开，一串设置写了 64 秒
		// （从编译目录启动的同一份程序是正常优先级，同样的负载下只要 4–7 秒）。这里把自己调回正常优先级。
		try
		{
			Process process = Process.GetCurrentProcess();
			if (process.PriorityClass == ProcessPriorityClass.Idle || process.PriorityClass == ProcessPriorityClass.BelowNormal)
			{
				process.PriorityClass = ProcessPriorityClass.Normal;
			}
		}
		catch (Exception ex)
		{
			Provider.LogHelper.WriteLog("启动", ex);
		}
		// 其它实例发来的请求：显示窗口 / 退出
		EventWaitHandle showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);
		ThreadPool.RegisterWaitForSingleObject(showEvent, delegate
		{
			Dispatcher.BeginInvoke((Action)delegate
			{
				(MainWindow as MainWindow)?.ShowFromTray();
			});
		}, null, -1, false);
		EventWaitHandle exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName);
		ThreadPool.RegisterWaitForSingleObject(exitEvent, delegate
		{
			Dispatcher.BeginInvoke((Action)delegate
			{
				(MainWindow as MainWindow)?.ExitApplication();
			});
		}, null, -1, false);
		Provider.LogHelper.DeleteOldLogs(30);
		base.OnStartup(e);
	}

	private static bool HasArgument(string[] arguments, string name)
	{
		return arguments.Any((string argument) => argument.Equals(name, StringComparison.OrdinalIgnoreCase));
	}

	private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
	{
		WriteCrashLog("界面线程", e.Exception);
		// 控制中心要一直开着管风扇和功耗，界面上的异常记下来就行，不退出
		e.Handled = true;
	}

	private void App_UnhandledException(object sender, UnhandledExceptionEventArgs e)
	{
		WriteCrashLog("后台线程", e.ExceptionObject as Exception);
		// 程序马上要退出了：不能让机器一直停在自动调节设置的 35 W 功耗墙上
		try
		{
			EmergencyCleanup?.Invoke();
		}
		catch (Exception ex)
		{
			WriteCrashLog("退出收尾", ex);
		}
	}

	private void App_UnobservedTaskException(object sender, UnobservedTaskExceptionEventArgs e)
	{
		WriteCrashLog("后台任务", e.Exception);
		e.SetObserved();
	}

	private static void WriteCrashLog(string where, Exception exception)
	{
		for (Exception ex = exception ?? new Exception("未知异常"); ex != null; ex = ex.InnerException)
		{
			Provider.LogHelper.WriteLog("未处理的异常（" + where + "）", ex);
		}
	}
}
