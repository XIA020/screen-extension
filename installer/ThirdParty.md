# 第三方组件与开源许可说明

- **Sunshine v2026.914.233613**（上游基线安装程序），GPL-3.0。对应上游版本与构建源代码见 https://github.com/LizardByte/Sunshine/tree/v2026.914.233613
- **同串流实时音源切换 Sunshine 运行时（`live-audio-host`）**，基于 `SunshineStream/Sunshine` 固定提交 `cae70da9f71595aa07e7948b11175bb2f5134787`（`v2026.1123.40502`）并应用同串流实时音源切换补丁构建，遵循 **GPL-3.0** 许可。完整 GPL-3.0 许可证全文、上游提交说明、构建参数与 UTF-8 无 BOM 对应源代码补丁 `live-audio-host-integration-cae70da.patch`（含 15 处源码修改与 1 个新增单测文件，可直接 `git apply --check` / `git apply`，SHA-256 `86211F2626BDE5E5BBB235616C0EA5C269D6DDB4875E8CE5A2CF4B57CCC2116B`）已随本程序打包于 `live-audio-host\LICENSE` 与 `live-audio-host\source\`。
- **Virtual Display Driver 25.7.23**，MIT。上游代码及许可见 https://github.com/VirtualDrivers/Virtual-Display-Driver/tree/25.7.23
- **Microsoft .NET 8 Windows Desktop Runtime 8.0.34**，由摄像头组件安装器按需获取。上游发布信息见 https://dotnet.microsoft.com/download/dotnet/8.0
- **Windows 虚拟摄像头组件**基于 VCamNetSample，随组件附带许可证。

## VB-Audio VB-CABLE Driver Pack 45

VB-CABLE 是 VB-Audio 提供的捐赠软件（Donationware）。安装包原样保留供应商的 ZIP，含原始许可说明与微软 WHQL 驱动签名。下载来源与捐赠入口见 [VB-Audio 官方页面](https://vb-audio.com/Cable/)。

`VBCABLE_Driver_Pack45.zip` 的 SHA-256 为 `B950E39F01AF1D04EA623C8F6D8EB9B6EA5C477C637295FABF20631C85116BFB`。
