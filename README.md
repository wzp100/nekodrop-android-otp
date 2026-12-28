# 安卓短信验证码 · NekoDrop

安卓手机收到短信，Windows 直接 **Ctrl + V**。插件通过蓝牙 MAP 读取新短信，在本机识别并自动复制验证码。手机无需安装应用，也无需浏览器扩展。

[下载安装包](https://github.com/wzp100/nekodrop-android-otp/releases/latest) · [构建与测试](https://github.com/wzp100/nekodrop-android-otp/actions/workflows/ci.yml) · [许可证](LICENSE)

## 连接手机

1. 在 Windows 蓝牙设置里配对自己的安卓手机。手机需要支持蓝牙消息访问（MAP）。
2. 在 NekoDrop 的 **设置 → 商店 → 模块来源** 添加 `wzp100/nekodrop-android-otp`，安装 **安卓短信验证码**。也可以从 Releases 下载 `.nekoplugin`，选择 **从文件安装**。这是[第三方来源](https://github.com/zheznanohana/nekodrop/blob/main/docs/MODULE-GUIDE.md)，未经官方商店审核。
3. 打开 **设置 → 插件**，启用插件，填写手机的蓝牙地址并保存。地址通常在手机 **关于本机 → 状态信息** 中，格式为 `12:34:56:78:9A:BC`。也可在电脑上运行 [Get-MapPhones.ps1](scripts/Get-MapPhones.ps1)，只列出 Windows 已发现 MAP 服务的设备和地址。
4. 在手机上允许该电脑访问短信。看到“安卓短信已连接”后，再接收一条新短信。可以用虚构消息“测试验证码 019283”验证粘贴结果。

电脑需要 Windows x64 和支持插件的 NekoDrop。手机蓝牙菜单里的授权名称可能是“共享消息”或“消息访问”。找不到该选项或始终无法连接时，请检查手机是否开放 MAP 服务、插件的蓝牙权限以及其他互联应用是否正在占用连接。清空地址并保存或停用插件即可停止监听。

## 处理范围与隐私

- 每次连接先记下收件箱中已有的短信标识，跳过离线期间的消息。之后每 10 秒检查一次，也能在状态栏点“立即检查”。每轮取最近 20 条记录，短时间内大量新短信可能漏检。
- 只处理 MAP 提供的 GSM/CDMA 短信。微信、邮件、彩信、RCS 和其他应用通知不在范围内。手机隐藏或未共享的内容无法识别。
- 使用 [OtpClipboard](https://github.com/wzp100/OtpClipboard) 的默认中英文规则，支持关键词前后的 4–8 位数字。每轮只复制最新匹配项，90 秒内跳过已成功复制的相同验证码。
- 手机授权后，插件会在本机读取新短信正文以判断是否包含验证码。插件不写短信日志、不保存验证码历史、不申请网络或读取剪贴板权限。手机蓝牙地址保存在 NekoDrop 的插件设置中。
- 复制会覆盖当前剪贴板。[NekoDrop 的剪贴板接口](https://github.com/zheznanohana/nekodrop/blob/v3.8.3/rust/crates/nekodrop-desktop/src/desktop/plugins_shared.rs#L224-L229)可能在桌面通知中显示验证码。Windows 剪贴板历史、同步及第三方剪贴板工具也可能保留它。请只在可信电脑上启用。

## 从源码构建

需要 Windows x64、PowerShell 7、.NET 10 SDK、.NET 8 目标包、Visual Studio 的 C++ 桌面开发工具及 Python 3.12。

```powershell
git clone --recurse-submodules https://github.com/wzp100/nekodrop-android-otp.git
Set-Location nekodrop-android-otp
./scripts/build.ps1
```

构建从固定版本的 [OtpClipboard 子模块](upstream/OtpClipboard) 引用 MAP 收件箱、OBEX 读取器和默认规则。脚本用 Native AOT 发布，打包后启动包内程序，通过模拟的 NekoDrop 消息和蓝牙数据测试，输出安装包与 SHA-256 到 `dist/`。自动化测试不连接真实手机，也不写系统剪贴板。
