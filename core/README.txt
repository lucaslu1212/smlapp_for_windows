mihomo 内核放置目录
====================

当前已放置：core/mihomo.exe（mihomo windows-amd64，v1-go121）

打包安装器时（tools/build-installer.ps1）会把本目录整体复制进 payload，
安装到目标机的 <安装目录>\core\ 下，主程序按默认配置 core/mihomo.exe 查找。

替换 / 升级内核
---------------
1. 打开 https://github.com/MetaCubeX/mihomo/releases
2. 下载 windows-amd64 版本（如 mihomo-windows-amd64-vX.Y.Z.zip）
3. 解压后覆盖本目录的 mihomo.exe
4. 重新运行打包脚本生成新的安装包

关于 wintun.dll
---------------
较新的 mihomo 版本已内置 Wintun 驱动，通常无需单独提供。
如果启动时报 "wintun.dll not found"，就把压缩包里附带的 wintun.dll
一并放到本目录（与 mihomo.exe 同级）。

说明
----
- TUN 模式需要管理员权限（程序本身已要求）。
- 启动后内核会自行创建虚拟网卡（名称由内核算出）并接管默认路由。
- 停止内核时，网卡与路由由内核自己回收。
- 如果内核启动失败，请查看 <数据目录>/clash/mihomo.log。

安全提示
--------
只从官方 Release 下载内核，不要使用来源不明的二进制。
本程序不校验内核签名，请自行确认文件来源可信。
