# 构建和验证

## 环境

Windows x64、Python 3.10+、.NET 8 SDK、.NET 6 桌面运行时、Windows 自带的 .NET Framework 4.x 编译器和 PowerShell 7。原版程序目标为 net6.0-windows，该框架已停止支持。首次构建需 NuGet 包源或本地缓存。安装 ILSpy 命令行工具时请固定版本。

```powershell
dotnet tool install -g ilspycmd --version 8.2.0.7535
```

## 从源代码构建

在仓库外准备未修改的官方 0.3.15 完整目录，保留 Assets、Fonts、runtimes 等层级。在项目根目录的 PowerShell 中运行以下命令。

```powershell
$original = Read-Host '原版程序的完整目录'
python build.py "$original"
pwsh -NoProfile -File tests/test_auto_rules.ps1
pwsh -NoProfile -File tests/test_fan_guard.ps1
python tests/test_install.py "$original"
python installer/package.py "$original"
```

构建脚本校验主 DLL、资源及生成代码的基线哈希，在本机还原界面，应用 changes.json 中的改动，合入 src 里的调节模块和项目模板。项目生成于 local/official-src，已存在时不会覆盖。重新生成请用全新工作目录。修改 src 后应重新生成，勿直接分发 local 里的文件。

安装器生成于 dist/Jiaolong-Setup.exe。它只接受默认 Program Files (x86) 下的蛟龙游戏控制中心目录。通过原版内容与差异数据在本机重建主 EXE、主 DLL 和 deps.json，从原程序的 runtimes 目录读取两份实际运行库。操作前核对哈希，首次安装备份五个文件，写入失败时尝试回滚。若上次操作中断且目录中只有已知版本，可再次运行同一安装器恢复。恢复只还原这五个文件，不重置配置或固件。

测试版安装逻辑通过独立编译参数构建，在临时副本上测试版本、资源、备份、模式检查和故障回滚。正式版不接受测试目录参数。测试不会启动控制中心或改变固件。打包后请在具备恢复条件的目标设备上验证实际授权提示、启动、调节与退出。

可选插件需 Rust Windows x64 工具链。

```powershell
cargo build --manifest-path traffic-monitor-plugin/Cargo.toml --release --locked --offline
```

将生成的 JiaolongFan.dll 放入已退出的 TrafficMonitor 的 plugins 目录，重启后在显示设置中选择对应项目。安装器不会代装插件。

## 开发与发布

审核 .githooks/pre-commit 后安装 Gitleaks 8.30.1 和 PowerShell 7，在本地执行 `git config --local core.hooksPath .githooks`。提交检查只接受允许清单中的路径，检查本机信息和密钥。若 Gitleaks 未加入 PATH，可用本地 Git 配置项 jiaolong.gitleaksPath 指定可信的可执行文件。截图须人工复核。

不要将原仓库的 Git 历史、原版备份、生成目录、系统配置、用户数据或个人测试日志导入项目。公开前按 [授权说明](NOTICE.md) 核对第三方许可，并对分发文件做签名和校验。
