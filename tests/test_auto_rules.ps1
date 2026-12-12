# Offline only. Compile AutoTuning.cs in memory against simulated data, a fake clock and an in-memory firmware queue.
# Run separately with pwsh -NoProfile -File tests\test_auto_rules.ps1
$ErrorActionPreference = 'Stop'
$source = Get-Content (Join-Path $PSScriptRoot '..\src\AutoTuning.cs') -Raw -Encoding utf8
$source = $source.Replace('using BLD.WMIOperation;', '').Replace('using GamingControlCenter.Provider;', '')
$source = $source.Replace('private static void MonitorLoop()', 'internal static void MonitorLoop()')
$source = $source.Replace('DateTime.UtcNow', 'Replay.Now').Replace('Thread.Sleep(', 'Replay.NoWait(')
$source = $source.Replace('!_stop.Token.WaitHandle.WaitOne(1000)', 'Replay.Advance()')
if (!$source.Contains('while (Replay.Advance())')) { throw 'Monitor loop changed' }
Add-Type -TypeDefinition ($source + @'
static class Sensors {
    public static int GpuSlowdownCelsius => 91;
    public static int CpuTemperature {get;set;}
    public static void ReadProcessor(out double load, out double speed) { load=Replay.Load; speed=0; }
    public static int CountBusyProcessors(double percent) => Replay.Busy;
    public static double ReadGpuPower() => Replay.Power;
    public static int ReadGpuUtilization() => Replay.Util;
    public static int ReadGpuTemperature() => Replay.Temp;
    public static bool GpuThermallyLimited() => Replay.Limited;
}
enum WMIMethodName { SystemPerMode, CPUPower, MaxFanSpeed, CPUThermometer }
static class WMIMethodServices {
    public static byte Mode=2, Fan=22;
    public static bool FailNextPower;
    public static int Attempts;
    public static bool TryGetByte(WMIMethodName name, out byte value) {
        value = name switch { WMIMethodName.SystemPerMode=>Mode, WMIMethodName.MaxFanSpeed=>Fan,
            WMIMethodName.CPUThermometer=>Replay.CpuTemp, _=>(byte)1 };
        return true;
    }
    public static bool SetValue(WMIMethodName name, byte value) {
        if(name==WMIMethodName.SystemPerMode) Mode=value;
        if(name==WMIMethodName.MaxFanSpeed) Fan=value;
        return true;
    }
    public static bool SetValue(WMIMethodName name, byte[] value) {
        if(value[0]==2) Attempts++;
        if(!FailNextPower) return true;
        FailNextPower=false;
        return false;
    }
}
static class LogHelper {
    public static void WriteLog(string key, string value) {}
    public static void WriteLog(string key, Exception ex) { throw ex; }
}
static class FirmwareQueue { public static void RunAndWait(Action action) => action(); public static bool Delay;
    public static Queue<Action> Pending = new Queue<Action>();
    public static void Post(Action action) {
        if(Delay) Pending.Enqueue(action);
        else action();
    }
}
static class StatusShare { public static void Publish(int busy) {} }

public static class Replay {
    public static DateTime Now = new DateTime(2026, 12, 12);
    public static double Power, Load;
    public static int Util, Temp, Busy;
    public static byte CpuTemp=80;
    public static bool Limited;
    private static int tick;
    public static void NoWait(int ms) {}
    private static void Expect(int ceiling) {
        if (WMIMethodServices.Fan != ceiling || AutoTuning.Quiet != (ceiling == 22))
            throw new Exception($"t={tick}: expected {ceiling}, actual {WMIMethodServices.Fan}");
    }
    public static bool Advance() {
        // Assertions are for the last completed tick. No real sensors or timers run.
        switch (tick) {
            case 30: case 34: case 45: case 49: Expect(22); break;
            case 50: case 69: case 73: Expect(35); break;
            case 74: Expect(38); break;
            case 84: Expect(41); break;
            case 114: Expect(50); break;
            case 158: Expect(35); break;
            case 190: case 220: Expect(35); break;
            case 300: Expect(22); break;
            case 305: Expect(35); break;
            case 375: Expect(22); break;
            case 380: Expect(35); break;
            case 402: Expect(44); break;
            case 440:
                Expect(44);
                if(AutoTuning.PowerLimit!=80) throw new Exception("95 C must hold at 80 W");
                break;
            case 456:
                if(AutoTuning.PowerLimit!=95) throw new Exception("missing 95 W with headroom");
                break;
            case 500:
                Expect(35);
                if(AutoTuning.PowerLimit!=55) throw new Exception("did not leave heavy load");
                break;
            case 1042:
                Expect(22);
                FirmwareQueue.Delay=true;
                break;
            case 1047:
                if(!AutoTuning.Writing || FirmwareQueue.Pending.Count!=1) throw new Exception("missing queued write");
                AutoTuning.Disable();
                AutoTuning.RestoreStandard(2,27,false);
                AutoTuning.Enable(false);
                FirmwareQueue.Pending.Dequeue()();
                if(!AutoTuning.Writing || WMIMethodServices.Fan!=22) throw new Exception("stale write");
                FirmwareQueue.Pending.Dequeue()();
                if(AutoTuning.Writing || WMIMethodServices.Fan!=27) throw new Exception("restore lost");
                FirmwareQueue.Delay=false;
                break;
            case 1053:
                Expect(22);
                WMIMethodServices.Attempts=0;
                WMIMethodServices.FailNextPower=true;
                break;
            case 1056: Expect(35); break;
            case 1078:
                if (WMIMethodServices.Attempts != 2) throw new Exception("power retry did not run once");
                break;
            case 1115: case 1130: Expect(44); break;
            case 1146: Expect(50); break;
            case 1190:
                Expect(50); // missing graphics readings must not be treated as idle
                Now=Now.AddMinutes(10);
                break;
            case 1194:
                if(AutoTuning.Quiet || AutoTuning.PowerLimit!=55) throw new Exception("bad resume");
                return false;
        }
        ++tick;
        Now=Now.AddSeconds(1);
        // A broken CPU counter must not suppress GPU escalation or thermal events.
        Load = tick >= 46 && tick <= 90 ? double.NaN : 5;
        // Missing utilization, a four-second spike and a high-utilization low-power desktop.
        Util=tick<=30 ? -1 : 90;
        Power=tick<=34 ? 30 : tick<=45 ? 24 : tick<=50 ? 25 : tick<=120 ? 90 :
            tick>=301 && tick<=305 ? 25 : 7;
        Temp=tick>=80 && tick<=120 ? 89 : tick<=120 ? 87 : 60;
        // At 87 degrees only actual thermal throttling should increase fan speed.
        Limited=tick>=70 && tick<80;
        if(tick>=376 && tick<=380) Power=-1; // utilization fallback
        if(tick>=381 && tick<=456) {
            Busy=24; Load=100; CpuTemp=tick<=440 ? (byte)95 : (byte)90;
        } else if(tick>456) {
            Busy=0; CpuTemp=80;
            if(tick%17==0) Load=32; // occasional desktop burst
        }
        if(tick>=1043 && tick<=1047) Power=26;
        if(tick>=1054) {
            Busy=0; Load=4; Temp=87; Power=90;
            Limited=tick>=1081;
        }
        if(tick>=1147) { Power=-1; Util=-1; Temp=-1; Limited=false; }
        return true;
    }
    public static void Run() {
        AutoTuning.Enable(false);
        AutoTuning.MonitorLoop();
    }
}
'@)
[GamingControlCenter.Replay]::Run()
'PASS: utilization, thermal events, fallback temperature, fan limits, recovery, missing sensors, multi-core thermal headroom, stale writes, manual restore, write retry, fan settling and resume.'
