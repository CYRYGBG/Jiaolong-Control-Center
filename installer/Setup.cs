// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using GamingControlCenter;

internal sealed class Setup
{
    const string Title = "蛟龙游戏控制中心增强版";
    const string Name = "蛟龙游戏控制中心";
    const string Backup = "Jiaolong-Original-0.3.15";
    static readonly string[] Names = {Name+".dll", Name+".deps.json", Name+".exe",
        "System.Management.dll","System.ServiceProcess.ServiceController.dll"};
    readonly Dictionary<string, byte[]> required = new Dictionary<string,byte[]>();
    readonly byte[][] oldHash = new byte[5][], newHash = new byte[5][], patches = new byte[5][];
    readonly string folder;
    string Original(string name) { return Path.Combine(folder, Backup, name); }
    string Target(string name) { return Path.Combine(folder, name); }

    static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    static void Safe(string path)
    {
        // Do not follow links when operating with administrator privileges.
        for (string p = Path.GetFullPath(path); p != null; p = Path.GetDirectoryName(p))
            if (File.Exists(p) || Directory.Exists(p))
                Require((File.GetAttributes(p) & FileAttributes.ReparsePoint) == 0, "不支持链接目录或文件：" + p);
    }

    static byte[] Read(string path)
    {
        Safe(path);
        var info = new FileInfo(path);
        Require(info.Exists && info.Length <= 33554432, "缺少文件或大小异常：" + path);
        return File.ReadAllBytes(path);
    }

    static bool Matches(byte[] bytes, byte[] hash)
    {
        using (var sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(bytes)) == BitConverter.ToString(hash);
    }

    internal Setup(string path)
    {
        folder = path;
        Safe(folder);
        using (var raw = Assembly.GetExecutingAssembly().GetManifestResourceStream("delta"))
        using (var input = new BinaryReader(new GZipStream(raw,CompressionMode.Decompress)))
        {
            int count = input.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                var file = Encoding.UTF8.GetString(input.ReadBytes(input.ReadInt32()));
                Require(!Path.IsPathRooted(file) && !file.Contains(".."), "文件清单异常");
                required.Add(file, input.ReadBytes(32));
            }
            for (int i = 0; i < Names.Length; i++)
            {
                oldHash[i] = input.ReadBytes(32);
                newHash[i] = input.ReadBytes(32);
                patches[i] = input.ReadBytes(input.ReadInt32());
            }
        }
    }

    byte[] Generate(int i, byte[] source)
    {
        if (i >= 3) return Read(Target(@"runtimes\win\lib\net6.0\" + Names[i]));
        using (var input = new BinaryReader(new MemoryStream(patches[i])))
        using (var output = new MemoryStream())
        {
            int len;
            while ((len = input.ReadInt32()) != 0)
            {
                if (len > 0) output.Write(source, input.ReadInt32(), len);
                else output.Write(input.ReadBytes(-len), 0, -len);
            }
            return output.ToArray();
        }
    }

    static void WriteNew(string path, byte[] bytes)
    {
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes,0,bytes.Length);
            stream.Flush(true);
        }
    }

    static void Replace(string dest, byte[] bytes)
    {
        Safe(dest);
        string tmp = dest + "." + Guid.NewGuid().ToString("N") + ".tmp";
        WriteNew(tmp, bytes);
        try { File.Replace(tmp,dest,null); }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    // 0 = original, 1 = this build, 2 = interrupted transaction.
    int State()
    {
        int changed = 0;
        for (int i = 0; i < Names.Length; i++)
        {
            byte[] file = Read(Target(Names[i]));
            if (Matches(file,oldHash[i])) continue;
            Require(Matches(file,newHash[i]), "文件与官方 0.3.15 或本补丁不符，已停止，未覆盖：" + Names[i]);
            changed++;
        }
        return changed == 0 ? 0 : changed == Names.Length ? 1 : 2;
    }

    void EnsureBackup(byte[][] original)
    {
        string path = Target(Backup);
        Safe(path);
        if (!Directory.Exists(path))
        {
            string temp = path + "." + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(temp);
            for (int i = 0; i < Names.Length; i++)
                WriteNew(Path.Combine(temp,Names[i]),original[i]);
            Directory.Move(temp,path);
        }
        for (int i = 0; i < Names.Length; i++)
            Require(Matches(Read(Original(Names[i])),oldHash[i]), "原版备份校验失败，未覆盖现有文件。");
    }

#if TEST
    internal int FailAfter;
#endif

    void Apply(bool restore, bool supported)
    {
        var before = new byte[5][];
        var after = new byte[5][];
        var finalHash = restore ? oldHash : newHash;
        if (!restore)
        {
            Require(supported,"机型不匹配或无法读取硬件信息，已取消安装。");
            foreach (var entry in required)
                Require(Matches(Read(Target(entry.Key)),entry.Value),"原版资源或运行库不匹配：" + entry.Key);
        }
        for (int i = 0; i < Names.Length; i++)
        {
            before[i] = Read(Target(Names[i]));
            Require(Matches(before[i],oldHash[i]) || (restore && Matches(before[i],newHash[i])),
                    "未知文件版本，已取消：" + Names[i]);
            after[i] = restore ? Read(Original(Names[i])) : Generate(i,before[i]);
            Require(Matches(after[i],finalHash[i]),"目标文件校验失败：" + Names[i]);
        }
        if (!restore) EnsureBackup(before);
        int done = 0;
        try
        {
            while (done < Names.Length)
            {
                string dest = Target(Names[done]);
                Require(Convert.ToBase64String(Read(dest)) == Convert.ToBase64String(before[done]), "文件已变化，请重试。");
                Replace(dest, after[done]);
                done++;
#if TEST
                if (done == FailAfter) throw new IOException("模拟中断");
#endif
            }
            Require(State() == (restore ? 0 : 1), "写入后校验失败");
        }
        catch (Exception ex)
        {
            var failed = new List<string>();
            while (done > 0)
            {
                int k = --done;
                try { Replace(Target(Names[k]),before[k]); }
                catch { failed.Add(Names[k]); }
            }
            if (failed.Count != 0)
                throw new IOException("回滚未完成，请退出控制中心并再次运行此工具恢复。未恢复文件：" + String.Join(", ",failed));
            throw new IOException("操作未完成，已撤销本次更改。"+ex.Message);
        }
    }

#if TEST
    // Only the separate test executable accepts an explicit path. It has no elevation manifest.
    static int Main(string[] args)
    {
        try
        {
            if (!File.Exists(Path.Combine(args[0],".test-fixture"))) return 4;
            var tool = new Setup(args[0]);
            if (args[1] == "status") { Console.WriteLine(tool.State()); return 0; }
            tool.FailAfter = Int32.Parse(args[2]);
            tool.Apply(args[1] == "restore",args[3] == "yes");
            return 0;
        }
        catch (Exception ex) { Console.WriteLine(ex.Message); return 1; }
    }
#else
    static bool Running()
    {
        var list = Process.GetProcessesByName(Name);
        foreach (var item in list) item.Dispose();
        return list.Length > 0;
    }

    [STAThread]
    static int Main()
    {
        try
        {
            bool first;
            using (var mutex = new Mutex(true,@"Global\JiaolongControlCenterPatch0315",out first))
            {
                Require(first,"安装器已打开。");
                string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),Name);
                Require(Directory.Exists(path),"未找到默认安装目录。请先安装官方 0.3.15。");
                var tool = new Setup(path);
                int state = tool.State();
                bool restore = state != 0;
                bool supported = restore || HardwareGate.Supported();
                Require(supported,"仅支持 MRID6-23、Ryzen 9 7845HX 和 RTX 4060 Laptop 的组合。");
                string action = restore ? "恢复原版" : "安装增强版";
                string detail = restore ? "将校验备份并恢复官方 0.3.15 文件。" :
                    "将先备份 5 个文件，再应用增强补丁。下次运行控制中心时默认自动调节，会修改功耗及风扇上限。";
                if (state == 2) detail = "检测到上次操作未完成。"+detail;
                if (MessageBox.Show(detail+"\n\n不修改驱动、服务或启动项。\n"+path+"\n\n确认"+action+"？",
                    Title,MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2) != DialogResult.Yes) return 0;
                while (Running())
                    if (MessageBox.Show("请先在托盘菜单退出控制中心，然后点击重试。",Title,
                        MessageBoxButtons.RetryCancel,MessageBoxIcon.Information) != DialogResult.Retry) return 0;
                tool.Apply(restore,supported);
                MessageBox.Show(action+"成功。请从原快捷方式启动。"+(restore ? "" : "\n再次运行本安装器可恢复原版。"),
                    Title,MessageBoxButtons.OK,MessageBoxIcon.Information);
                return 0;
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message,Title,MessageBoxButtons.OK,MessageBoxIcon.Warning);
            return 1;
        }
    }
#endif
}
