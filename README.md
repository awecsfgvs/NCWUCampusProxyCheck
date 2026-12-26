# NCWU 校园网代理检查（NCWUCampusProxyCheck）

Windows 小工具：连接校园网前检查系统代理状态；当代理开启且连着校园网 Wi-Fi（SSID 为 `NCWU`）时，立即断开该 Wi-Fi 并把窗口置顶变红。

单文件 C# WinForms 程序，只依赖 Windows 自带的 .NET Framework 4.x。

## 功能

- 每 2 秒检查一次 Windows 系统代理设置：
  - 手动代理（`ProxyEnable`）或配置脚本（PAC）开启 → 红色提示「不可以连校园网」；
  - 只开了自动检测 → 黄色提示「先确认，再连校园网」；
  - 直连 → 绿色提示「可以连接校园网」。
- 识别校园网：读取 `netsh wlan show interfaces` 输出里的 `SSID` 字段，等于 `NCWU` 视为连着校园网。
- 触发条件：系统代理开启 **且** 连着 `NCWU`：
  - 用 `wlanapi.dll` 的 `WlanDisconnect` 断开当前无线连接，只断 Wi-Fi，不禁用网卡；断完复查 SSID，没离开会再试一次；
  - 窗口整窗变红、标题变为「正在断开 NCWU」→「已断开 NCWU」，`TopMost` 置顶并切到前台；
  - 代理关掉后才恢复普通界面。
- 设置页：主界面「设置」按钮打开独立窗口，「开机自启」开关写入/删除
  `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` 下的 `CampusProxyCheck`，值为当前 exe 的完整路径。写入失败时复选框回退并弹提示。

## 构建

用 .NET Framework 4.x 自带的 `csc`（`C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`）：

```
csc /target:winexe /out:校园网代理检查.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll CampusProxyCheck.cs
```

带图标和清单（可选）：

```
csc /target:winexe /win32icon:CampusProxy.ico /win32manifest:app.manifest /out:校园网代理检查.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll CampusProxyCheck.cs
```

## 测试

```
csc /out:Verify.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll Verify.cs
Verify.exe .\校园网代理检查.exe
```

`Verify` 通过反射调用内部类，会临时改系统代理开关和自启注册表项来跑触发逻辑，跑完会还原。跑测试时别同时连着 `NCWU` 又开着代理，否则会真的断网。

## 文件

- `CampusProxyCheck.cs` 主程序（WinForms）
- `Verify.cs` 自动化测试
- `CampusProxy.ico`、`app.manifest` 图标与清单
