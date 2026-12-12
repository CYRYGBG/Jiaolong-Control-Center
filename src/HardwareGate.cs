// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Management;

namespace GamingControlCenter
{
    internal static class HardwareGate
    {
        private static bool ContainsDevice(string table, string fragment)
        {
            using (var query = new ManagementObjectSearcher("SELECT Name FROM " + table))
            using (var rows = query.Get())
                foreach (ManagementObject row in rows)
                    if (Convert.ToString(row["Name"]).IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
            return false;
        }

        internal static bool Supported()
        {
            try
            {
                using (var query = new ManagementObjectSearcher("SELECT Manufacturer,Product FROM Win32_BaseBoard"))
                using (var rows = query.Get())
                    foreach (ManagementObject row in rows)
                        if (String.Equals(Convert.ToString(row["Manufacturer"]).Trim(), "MECHREVO", StringComparison.OrdinalIgnoreCase)
                            && Convert.ToString(row["Product"]).Trim() == "MRID6-23")
                            return ContainsDevice("Win32_Processor", "7845HX")
                                && ContainsDevice("Win32_VideoController", "RTX 4060 Laptop");
            }
            catch (Exception) { return false; }
            return false;
        }
    }
}
