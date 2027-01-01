# Aurora 0.5.2 组件与许可

本版新代码及原创图标、壁纸按 GPL-3.0-or-later 提供，见 LICENSE。此前 0.2 的 MIT 代码仍按 legacy/0.2/LICENSE 授权。公开仓库 https://github.com/lushiwen2583733126-star/aurora-player 。发布二进制时请一并提供同版本完整源码、构建脚本及本文件。公开包不捆绑 mpv、FFmpeg、Python、NVIDIA SDK 或 ReShade。

## 随包明文着色器

- [ArtCNN](https://github.com/Artoriuz/ArtCNN/tree/0837e5326e710f49e2ab0a8d995da0708047442e/GLSL) C4F32、C4F32_DS、C4F32_DN、C4F16 和 [CfL](https://github.com/Artoriuz/glsl-chroma-from-luma-prediction/tree/066dff964b83aa34e893de25d590874bf8c8e94f) 为 MIT。保留文件头及 licenses/art-LICENSE、cfl-LICENSE。
- [igv FSRCNNX 1.1](https://github.com/igv/FSRCNN-TensorFlow/releases/tag/1.1) 与 [SSimDownscaler](https://gist.github.com/igv/36508af3ffc84410fe39761d6969be10/38992bce7f9ff844f800820df0908692b65bb74a) 为 LGPL-3.0-or-later。明文源码在 assets/shaders，可修改替换，许可全文见 licenses/COPYING.LGPLv3、COPYING.GPLv3。0.5.2 另含本机 mpv.lite 的 FSRCNNX_x2_8_0_4_1.glsl，保留其 1.2 倍门槛和许可。原有 FSRCNNX 16 的两轴启用门槛从上游 1.3 调至 1.2，文件首行标出改动，保留网络系数和原许可。
- Detail.glsl、observe.lua、motion.vpy 为 Aurora 自有实现。所有着色器以随附源码为准。

## 用户确认后由上游获取的独立程序

[mpv v0.42.0](https://github.com/mpv-player/mpv/releases/tag/v0.42.0) 的 [构建记录](https://github.com/mpv-player/mpv/actions/runs/41936479105) 和 [许可说明](https://github.com/mpv-player/mpv/blob/v0.42.0/Copyright)。使用 x86_64-w64-mingw32-full，GPL 构建，内置 FFmpeg git-2026-11-04-baa68e6。应用仅通过独立进程和 JSON IPC 控制。未执行注册脚本。压缩包和 mpv.exe 的 SHA-256 分别为

    c7d4ff6a67dd33659f71d81efa56335fea2213c7522fd67235f3abf0d9ea1dbd
    dd3e3adb8987bf88fc26d5f7d9cf9b5b096980f86b63698c3b1e2f34c654fe3b

## 可选组件

公开包中的 `tools/cat/bridge.py` 为本项目的 GPL-3.0-or-later 接收端。Python/Tcl/Tk 与第三方猫抓浏览器扩展未随包分发，需用户按意愿自行准备；不安装扩展、不注册系统协议。

[yt-dlp](https://github.com/yt-dlp/yt-dlp#licensing) 为用户自备的独立可执行程序。不同发行形式可能包含其他许可的组件。公开便携包与源码不包含此程序或其缓存。

[MyPlayerGO 补帧桥 1.0](https://github.com/WhiteBr1ck/MyPlayerGO/releases/tag/extensions) 中 [vsvfx](https://github.com/WhiteBr1ck/MyPlayerGO/tree/v0.0.28/build/tools/vsvfx) 单独采用 MIT。该扩展含 Python 3.15.2（PSF）、VapourSynth R82（LGPL 2.1+）及微软运行库，原许可与来源在扩展的 NOTICE.txt、licenses 中。桥接 ZIP SHA-256 为 8514bf8d8ca32c105c8ca81330b6018c53cf1e420543e49245f13be9ef12d9ca。

[NVIDIA VFX 0.2.1.0](https://pypi.org/project/nvidia-vfx/0.2.1.0/) 为专有软件。先阅读 [NVIDIA 软件协议](https://www.nvidia.com/en-us/agreements/enterprise-software/nvidia-software-license-agreement/) 和 [AI 产品条款](https://www.nvidia.com/en-us/agreements/enterprise-software/product-specific-terms-for-ai-products/)。同意后从 [NVIDIA 官方索引](https://pypi.nvidia.com/nvidia-vfx/) 按需获取 cp312-abi3-win_amd64 轮子，SHA-256 为 2170cb0ae71e6bfe8524b7945dd21c6a81dbb3cb9292daa803cda2cb38b2f69d。仅提取补帧库与许可。不接受可继续使用普通播放及超分。

自备的独立 ReShade、各插件及 NVIDIA 二进制不在 Aurora 开源许可范围内，不应把本机版重新打包公开。项目与上述第三方无官方隶属关系。
