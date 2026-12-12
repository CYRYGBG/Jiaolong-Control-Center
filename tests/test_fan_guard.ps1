# Offline only. Replace the entire WMI transport before compiling the guard and test in memory.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$wmi = Join-Path $root 'local\official-src\BLD.WMIOperation'
$source = Get-Content (Join-Path $wmi 'WMIMethodServices.cs') -Raw -Encoding utf8
$cut = $source.IndexOf('lock (SyncRoot)', [StringComparison]::Ordinal)
if ($cut -lt 0) { throw 'WMI implementation changed' }
$source = $source.Substring(0, $cut).Replace('using System.Management;', '')
if ($source -match 'ManagementObject|InvokeMethod|MiInterface|System.Management') { throw 'Unexpected WMI reference' }
$source += "return Tuple.Create(true, inData); } }" + [Environment]::NewLine
foreach ($name in 'WMIMethodType', 'WMIMethodName') {
    $source += (Get-Content (Join-Path $wmi "$name.cs") -Raw -Encoding utf8).Replace('namespace BLD.WMIOperation;', '')
}
Add-Type -TypeDefinition ($source + @'
public static class GuardTest {
    public static void Run() {
        var field = WMIMethodName.MaxFanSpeedSwitch;
        if((int)field!=20 || (int)WMIMethodType.Set!=251) throw new Exception("Wrong field");
        for (int i=0; i<=255; i++) {
            bool expected=i==1;
            if(WMIMethodServices.SetValue(field, (byte)i)!=expected ||
               WMIMethodServices.SetValue(field, new byte[]{(byte)i})!=expected)
                throw new Exception("Unexpected result for " + i);
        }
        if(!WMIMethodServices.TryGetByte(field, out _) ||
           !WMIMethodServices.SetValue(WMIMethodName.MaxFanSpeed, (byte)22) ||
           WMIMethodServices.ExcMethod(new byte[31]).Item1 ||
           WMIMethodServices.ExcMethod(null).Item1) throw new Exception("packet validation failed");
    }
}
'@)
[BLD.WMIOperation.GuardTest]::Run()
'PASS: fan switch guard across both overloads and all 256 values, read path and packet length. No WMI transport loaded.'
