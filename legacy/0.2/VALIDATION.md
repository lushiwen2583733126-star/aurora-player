# Validation · 0.2 preview

Local Windows test workstation, RTX 5060 8GB, 4K 160Hz display, MPV 0.41.0-series, 2026-12-25 local time. Synthetic silent 1920×1080 test clips (24 and 30 fps), not real media or subjective quality benchmarks.

| Case | Observed result |
|---|---|
| Standard MPV, isolated profile | 30 fps, playback position 5.03 s of a 36 s clip at sample, 0 recorded drops; no private enhancement scripts were present. |
| Lite → DLSS5/ReShade | At 7.000 s, paused, speed 1.25, volume 32. Target player retained 7.000 s, paused, speed 1.25, volume 32. |
| DLSS5/ReShade → Lite | Original Alt+6 script-message bridge triggered switch. Both engines reported 11.041667 s, paused, speed 1.25, volume 32. |
| Lite shader and RTX VSR | MPV properties confirmed ArtCNN/CfL/SSim shader chain and independently selected NVvsr filter (2×). Only one active enhancement route when switching. |
| Lite automatic interpolation (0.1 precursor) | 1080p24 → 96 fps, marker recorded 514 generated / 545 observed frames and zero drops in one short sample. Turning off restored 24 fps and ArtCNN chain. This was verified on the same original compatible Lite script family; not guaranteed for other installations. |
| DLSS5/ReShade isolated comparison | In a cold local run, embedded window advanced 3.08 s in 17.42 s wall time; native standalone advanced 7.79 s in 8.03 s wall time. Both used the same engine/runtime and same source. The native run reported five dropped frames. The frontend therefore defaults to the native independent window for this optional engine. |
| Privacy and isolation | Eight original configuration files retained identical SHA-256 hashes before and after the dual switch test, including original ReShade settings. Third-party engine files remained in a local runtime excluded from repository. |
| Source tests | Two unittest cases verify isolated standard configuration and dual clone exclusions/no overwrite, passing. |

The ReShade add-on log confirmed delivery of neural processing frames on the local compatible installation. No claim of official NVIDIA DLSS product compatibility or image-quality improvement is made. State shown from configuration is not proof that a neural processing path is active. The F6 actual physical-key effect and mixed network/audio/subtitle playback are not independently verified in this release. Short 1.25× DLSS5 runs showed presentation stalls and drops, so real-time performance is not guaranteed. HDR passthrough, all codecs, third-party scripts, network authentication/streaming, and other drivers/GPUs remain unvalidated.

To reproduce the standard playback test, use a local installation and a silent synthetic 1080p30 clip; inspect the UI status and MPV IPC properties in a standalone sandbox. For dual mode tests, first import a compatible locally installed engine pair, pause at a known position and switch to the other engine, then return; compare position, pause, speed, volume and the filter chain. Never rely on configuration state alone to infer active rendering.
