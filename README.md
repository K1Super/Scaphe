# Scaphe

Scaphe 是一个 Windows 桌面悬浮钟，以无边框玻璃卡片显示中国标准时间（UTC+8）。

## 功能

- 以 NTP 为主、HTTP 时间接口为辅校准北京时间，不依赖系统本地时间
- 分层窗口透明玻璃底，桌面与动态壁纸由系统合成器实时透出，无抓屏与逐帧纹理开销
- 自定义拖拽循环，拖动过程中背景与窗口位置保持同一渲染节拍
- 秒刻度带、等宽数字、字距控制的刻度盘式排版
- 托盘常驻、窗口隐藏与唤回、始终置顶、开机自动启动
- 单实例运行，重复启动时唤醒已有窗口
- 位置与置顶状态持久化到本地配置

## 环境要求

- Windows 10 / 11 x64
- 运行：.NET 10 Desktop Runtime
- 构建：.NET 10 SDK
- 安装包：Inno Setup 7

## 构建

```powershell
# 仅发布程序
.\scripts\build.ps1 -SkipInstaller

# 发布程序并编译安装包
.\scripts\build.ps1
```

产物：

- `artifacts\publish\win-x64\`：框架依赖发布目录
- `dist\portable\Scaphe.exe`：单文件便携版
- `dist\Scaphe-Setup.exe`：安装包

安装包创建的开始菜单快捷方式与卸载项显示名为「中国时间」，可执行文件名为 `Scaphe.exe`。

## 使用

- 左键拖动窗口
- 右键打开菜单：隐藏悬浮窗、始终置顶、开机自动启动
- 托盘图标左键显示或隐藏窗口，右键打开同一菜单

## 项目结构

```
App.xaml / App.xaml.cs        应用入口、单实例与进程信号
MainWindow.xaml / .cs         悬浮窗界面与交互
TimeService.cs                NTP / HTTP 时间校准
SecondScale.cs                秒刻度带
TrackedText.cs                固定字距标签
TrayService.cs                托盘图标与入口
AutoStart.cs                  开机启动注册表项
Settings.cs                   窗口位置与置顶状态持久化
Theme.xaml                    字体、颜色与控件样式
Assets/Scaphe.ico             应用图标
installer/Scaphe.iss          Inno Setup 安装脚本
scripts/build.ps1             发布与打包脚本
```

## 实现要点

- 主窗口使用分层窗口逐像素透明，玻璃背景由系统合成器实时生成，进程内不抓屏
- 动态壁纸与视频按自身节拍播放，浮窗只绘制文字与刻度，不参与背景像素处理
- 拖动使用自定义鼠标捕获循环，不使用系统 `DragMove` 模态移动
- 时间显示固定按 UTC+8 输出，网络不可用时保留上一次校准偏差
