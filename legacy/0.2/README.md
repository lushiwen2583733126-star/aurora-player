# Aurora Player · 极光放映室

A local-first Windows desktop frontend for MPV, with wallpaper switching, a lightweight video library, and an optional adapter for an existing Lite / DLSS5-ReShade dual-engine installation.

一个面向 Windows 的本地媒体播放器前端。目标是让 MPV 的播放、片库、视觉主题与兼容的画质增强配置更容易使用。当前为 0.2 preview，非完整媒体中心。

## 功能 / Features

- 首页壁纸选择：内置三种主题、导入多张本地图像并循环切换，仅影响前端。
- 本地视频片库：导入文件或文件夹、搜索、缩略图（需要 FFmpeg）、断点续播。移除条目不删除媒体文件。
- 标准 MPV 播放：内嵌视频、进度、暂停、音量、倍速，全部在本地运行。
- 可选双引擎：导入具有 `mpv.lite` / `mpv-dlss5` 两个子目录的兼容已有安装。Lite 支持已有 ArtCNN、FSRCNNX、RTX VSR、AI 插帧脚本，前端通过 IPC 调用；具体功能由用户提供的安装及设备决定。
- DLSS5/ReShade 模式保留独立原生播放窗口，与首页、进度及播放控制共用状态；Alt+6 可以切换引擎，F6 是兼容安装的原生神经渲染热键。前端显示 ReShade 配置标志，不把它当作已运行神经渲染的证明。

## Quick start / 使用方法

1. Install Python 3.10+ for Windows with Tk and provide a working MPV executable. [MPV downloads](https://mpv.io/installation/). FFmpeg is optional for basic playback and required for image conversion/video thumbnails.
2. 双击 `Launch-Aurora.cmd`，或运行 `python aurora.py`。进入「外观与引擎」选择你的 `mpv.exe`。先绑定引擎，再打开影片。
3. For the optional dual engine workflow, choose “导入原版双引擎目录”. The directory must contain both `mpv.lite/portable_config` and `mpv-dlss5/portable_config`, plus their compatible binaries and dependencies. Or invoke `python engine_profiles.py "YOUR_MPV_ROOT"`.
4. 双引擎导入会创建本地独立副本（可能占用数 GB），不会覆盖原安装。源安装由用户提供；本仓库不附带任何 MPV、VapourSynth、ReShade、RenoDX、着色器、DLSS 或 NVIDIA SDK 二进制，也不提供下载或绕过许可证的方法。

The standard mode deliberately works without the special dual-engine installation, but does not expose its proprietary or third-party enhancements. Import only installations you trust; their scripts and add-ons run locally on your machine.

## 本机实测 / Validation

See [VALIDATION.md](VALIDATION.md) for the prototype's test coverage and known limitations. Short local synthetic video tests do not establish universal driver compatibility, long-session performance, HDR accuracy, or subjective visual improvements.

## 开发

```powershell
python -m unittest discover -s tests -v
python aurora.py
```

The repository owns only the GUI and adapter code. Local runtime/configuration, media, wallpaper imports, credentials and logs stay out of Git. The app references existing user-supplied MPV and compatible integrations over local IPC; the source here is independently written and does not contain upstream player code.

## License / 许可

MIT for Aurora's original source. MPV and the other separately obtained components each have their own license. See [MPV copyright](https://github.com/mpv-player/mpv/blob/master/Copyright). MyPlayerGO was a usability reference; no code or images were copied from it.
