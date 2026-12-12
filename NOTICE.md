# 项目与许可

蛟龙游戏控制中心增强版（Jiaolong-Control-Center）为独立维护的非官方项目，与机械革命及原厂软件提供方无隶属或背书关系。

## 自研部分

Copyright (C) 2026 Jiaolong-Control-Center contributors

本项目有权许可的原创代码采用 GNU 通用公共许可证第 3 版（仅此版本，SPDX 标识 GPL-3.0-only）。包括原创的自动调节逻辑、传感器采样、固件写入队列、状态共享、硬件兼容性检查、安装与构建工具、测试及插件实现。完整条款见 [LICENSE](LICENSE)。在适用法律允许范围内，本软件不提供任何担保。

## 第三方内容

原厂软件、界面、图标、商标、字体、截图及补丁涉及的原有代码仅供学习参考。相关权利归原权利人所有，本项目不授予这些内容的再分发权。学习参考声明不能代替许可。请使用合法取得的原版软件，遵守相应许可。

原厂 0.3.15 程序、驱动、字体库及完整资源不随源码包提供。changes.json 包含修改清单及代码片段，docs/preview.png 展示原版界面上的改动。安装器包含二进制差异数据。对外发布前，需分别核对补丁、截图、生成程序和第三方依赖的授权及许可证兼容性。

构建过程中使用 Microsoft .NET、System.Management、ILSpy 与 ICSharpCode.BamlDecompiler。插件适配 TrafficMonitor 接口，通过系统驱动使用 NVIDIA NVML。各第三方工具、库和接口沿用其各自许可。
