# 安卓短信验证码 · NekoDrop

安卓手机收到短信，Windows 直接 **Ctrl + V**。插件通过蓝牙 MAP 读取新短信，在本机识别并自动复制验证码。手机无需安装应用，也无需浏览器扩展。

[下载安装包](https://github.com/wzp100/nekodrop-android-otp/releases/latest) · [构建与测试](https://github.com/wzp100/nekodrop-android-otp/actions/workflows/ci.yml) · [许可证](LICENSE)

## 连接手机

1. 在 Windows 蓝牙设置里配对自己的安卓手机。手机需要支持蓝牙消息访问（MAP）。
2. 在 NekoDrop 的 **设置 → 商店 → 模块来源** 添加 `wzp100/nekodrop-android-otp`，安装 **安卓短信验证码**。也可以从 Releases 下载 `.nekoplugin`，选择 **从文件安装**。这是[第三方来源](https://github.com/zheznanohana/nekodrop/blob/main/docs/MODULE-GUIDE.md)，未经官方商店审核。
3. 启用后，如果 Windows 只连接了一台可识别的安卓候选手机，插件会直接使用它。需要选择时，打开侧栏 **安卓短信验证码**，点击手机旁的 **连接**。在手机上允许这台电脑访问短信。
4. 收到新短信后按 **Ctrl + V** 粘贴。页面底部的 **测试验证码** 使用虚构短信，按当前设置测试通知或复制。验证蓝牙全流程时，可让手机收到一条内容为“测试验证码 019283”的普通短信。

### 管理手机

- 支持多台手机同时接收。插件记住选择，断线自动重连。点击某台手机的 **断开** 即停止监听，重启后也不会再自动选择它。
- 页面显示蓝牙名、MAC、系统识别结果和 Windows 能读到的电量。根据蓝牙设备类别、厂商、型号和名称推测手机类型，无法确认实际操作系统。找不到手机时先看 **其他设备**。
- 已连接的手机无需重复配对。插件仍需通过 NekoDrop 建立自己的 MAP 消息通道。如果连接失败，请检查手机的“消息访问”或“共享消息”权限、插件的蓝牙权限和其他互联应用是否占用通道。
- 旧版配置的手机地址继续生效。列表中没有手机时，可在插件设置中填写备用地址，保存后在侧栏选择。也可用 [Get-MapPhones.ps1](scripts/Get-MapPhones.ps1) 查找 Windows 已发现的 MAP 设备。

## 接收设置

在侧栏直接调整，开关会在本机保存。

- **自动复制验证码** 默认开启。关闭后，插件发送提醒，并在管理页暂存最近一条验证码 60 秒，点击「复制并显示」即可复制。
- **通知验证码打码** 默认关闭。开启后，通知只显示首尾两位，例如 `1****6`。[NekoDrop 3.8.3 的复制操作会另发明文通知](https://github.com/zheznanohana/nekodrop/blob/v3.8.3/rust/crates/nekodrop-desktop/src/desktop/plugins_shared.rs#L224-L229)，因此打码时暂停自动复制。手动复制也会触发明文通知。关闭打码后恢复之前的复制偏好。
- **通过蓝牙免提读取电量** 默认开启。Windows 没有百分比时，插件在短信连接成功或点击「刷新列表」时，通过 HFP 短暂查询已选择手机的电量，显示上次读取的档位和时间。`4/5 格` 表示手机报告的档位，无法换算为精确百分比。查询完成即释放连接，不开启通话音频。

## 处理范围与隐私

- 每次连接先记下收件箱中已有的短信标识，跳过离线期间的消息。优先订阅 MAP 新短信事件。手机成功回连并完成握手后停止定时查询。事件通道不可用时，每 10 秒检查一次。随时可点“立即检查”。每轮取最近 20 条记录，短时间内大量新短信可能漏检。
- 只处理 MAP 提供的 GSM/CDMA 短信。微信、邮件、彩信、RCS 和其他应用通知不在范围内。手机隐藏或未共享的内容无法识别。
- 使用 [OtpClipboard](https://github.com/wzp100/OtpClipboard) 的默认中英文规则，支持关键词前后的 4–8 位数字。每轮只处理最新匹配项，90 秒内跳过已成功复制的相同验证码。
- 手机授权后，插件会在本机读取新短信正文以判断是否包含验证码。插件不写短信日志、不保存验证码历史、不申请网络或读取剪贴板权限。仅将选择的设备地址和开关状态保存在插件数据目录，手动填写的备用地址由 NekoDrop 设置保存。
- 复制会覆盖当前剪贴板。[NekoDrop 的剪贴板接口](https://github.com/zheznanohana/nekodrop/blob/v3.8.3/rust/crates/nekodrop-desktop/src/desktop/plugins_shared.rs#L224-L229)可能在桌面通知中显示验证码。Windows 剪贴板历史、同步及第三方剪贴板工具也可能保留它。请只在可信电脑上启用。

## 从源码构建

需要 Windows x64、PowerShell 7、.NET 10 SDK、.NET 8 目标包、Visual Studio 的 C++ 桌面开发工具及 Python 3.12。

```powershell
git clone --recurse-submodules https://github.com/wzp100/nekodrop-android-otp.git
Set-Location nekodrop-android-otp
./scripts/build.ps1
```

默认规则引用固定版本的 [OtpClipboard 子模块](upstream/OtpClipboard)。[MAP 实现](src/Map) 在其收件箱和 OBEX 读取器上增加通知注册与事件服务。脚本编译 C++/WinRT 蓝牙设备枚举代码并静态链接到 Native AOT 程序，打包后启动包内程序，通过模拟的 NekoDrop 消息和蓝牙数据测试，输出安装包与 SHA-256 到 `dist/`。自动化测试不连接真实手机，也不写系统剪贴板。
