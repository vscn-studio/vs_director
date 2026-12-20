# VS Director 更新日志 / Changelog

按 `modinfo.json` 中的版本号倒序排列。日期取自首次写入该版本号的提交。点击版本下方的链接可查看从上一版到本版的全部改动。首版链接指向仓库的初始提交。同一版本号下的测试包改动归入包含它们的下一个版本。

Versions follow `modinfo.json`, newest first. Each date marks the commit that first set that version. Each link compares the version with its predecessor. The earliest version links to the initial commit. Changes tested under an existing version number appear in the next version that includes them.

## 1.0.4-pre.10 · 2026-12-21

[1.0.4-pre.9 → 1.0.4-pre.10 · 8c3a842...ef8c4f2](https://github.com/vscn-studio/vs_director/compare/8c3a842f9aefd8cee777f16d5881d387f07a427c...ef8c4f2193692aa21fb90b856e6b0b71f04c03aa)

**贡献者 / Contributors** · [@TGU-HansJack](https://github.com/TGU-HansJack)

**中文**

- 将“同时录制实体上限”设为 **0**，可录制客户端已加载且符合条件的全部实体，包括远处实体。默认上限仍为 256。启用上限时，录制会优先考虑玩家和当前机位附近的道具。取消上限可能降低帧率并增大回放文件。
- 回放会跟随录制时的日期和时间。要让昼夜或四季平滑变化，在“天气与环境”的两个相邻关键帧上都开启对应的覆盖选项，再在前一帧将“时间与季节插值”设为“线性”。时间从 00:00 到 24:00 可演示一整天，季节进度从 0 到 1 可演示一整年。
- 回放跳转时同步刷新阳光亮度和日落颜色。调整雾、云密度或全亮设置时保留游戏刚更新的环境光，减少天空颜色和云层亮度突变。
- 修复长按右键连续采集树脂时多处树脂在回放中一起消失、活板门打开后门板消失的问题。
- 改进 Chinese Farming 推车位置和 Billposting 羊皮纸文字的回放显示。旧回放中缺失的实体轨道需要重新录制。
- 改进离屏画面中 Carry On 手持和背负物品的显示，修正骑乘时手推车贴在镜头上方的问题，减少大型车辆在画面边缘提前消失的情况。

**English**

- Set **Recording actor limit** to **0** to record all eligible entities loaded by the client, including distant ones. The default remains 256. With a limit, capture prioritizes players and props near the player or active camera. Removing the limit can lower frame rates and increase replay size.
- Playback follows the recorded date and time. For a smooth transition, enable the same time or season override on two adjacent **Weather and environment** keyframes and set **Time and season interpolation** to **Linear** on the first. Use 00:00 to 24:00 for a full day or season progress 0 to 1 for a full year.
- Seeking now refreshes sunlight and sunset colors together. Fog, cloud density and full-bright overrides preserve the game’s latest ambient lighting to reduce sudden changes in sky color and cloud brightness.
- Fixed resin deposits disappearing all at once during playback of a continuous harvest and trapdoor panels disappearing when opened.
- Improved playback of Chinese Farming cart positions and Billposting parchment text. A new recording is needed for entity tracks missing from older replays.
- Improved offscreen rendering of items held or worn on the back with Carry On. Corrected carts appearing above the camera while mounted and reduced premature clipping of large vehicles at the edge of the frame.

<details>
<summary>提交明细 / Commit details · 4 commits</summary>

| 提交 / Commit | 作者 / Author | 改动 | Change |
| --- | --- | --- | --- |
| [`e146506`](https://github.com/vscn-studio/vs_director/commit/e146506f81377045b92fb6df761bdfe1c36199f1) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 补录 pre.1 至 pre.9 的中英文更新日志 | Documented pre.1 through pre.9 in Chinese and English |
| [`9ad2c75`](https://github.com/vscn-studio/vs_director/commit/9ad2c7540c448f1699d7de11139c52fa595b0de8) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 添加相邻版本间的完整改动对比链接 | Linked each release to the full comparison with its predecessor |
| [`3904059`](https://github.com/vscn-studio/vs_director/commit/3904059533bd08e02a352bad2c48e2b4f88b650f) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 为更新日志补充贡献者、提交和已合并的拉取请求链接 | Credited contributors and linked individual commits and merged pull requests |
| [`ef8c4f2`](https://github.com/vscn-studio/vs_director/commit/ef8c4f2193692aa21fb90b856e6b0b71f04c03aa) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 新增不限实体数量选项和时间、季节插值，改进回放还原、天空光照与离屏渲染 | Added uncapped entity recording and time and season interpolation, and improved replay fidelity, sky lighting and offscreen rendering |

</details>

## 1.0.4-pre.9 · 2026-12-20

[1.0.4-pre.8 → 1.0.4-pre.9 · f8f0149...8c3a842](https://github.com/vscn-studio/vs_director/compare/f8f014915162fbcef6d9d77eca045c0f7988076c...8c3a842f9aefd8cee777f16d5881d387f07a427c)

**贡献者 / Contributors** · [@TGU-HansJack](https://github.com/TGU-HansJack)

**中文**

- 使用 OBS 并启用 WebSocket 后，可在暂停菜单点击“准备离屏”，在 OBS 中预览构图。调整视角后点击“开始录制”锁定机位，或点击“取消准备”退出预览。预览最高 30 fps，正式录制沿用设置的帧率。
- 修复第一人称预览和近距离离屏拍摄时玩家模型遮挡镜头的问题，包括玩家处于睡姿时的情况。
- FFmpeg 实时录制优先在 GPU 上转换为 NV12，减少传输量。设备不支持时自动回退到 BGRA。近距离离屏拍摄可复用主视角阴影贴图。
- 录制回放时复用物品、实体和动画数据，减少临时内存分配。播放和导出时根据角色数据量调整缓存，后台预读姿态页，减少大量角色同屏时的重复解码。
- 避免回放世界中的方块实体为已录制的循环音效重复申请 OpenAL 声源，保留时间轴中的声音。

**English**

- With OBS WebSocket enabled, select **Prepare offscreen** in the pause menu to frame a shot in OBS. Select **Start recording** to lock the camera or **Cancel preview** to exit. Preview runs at up to 30 fps. Recording uses the configured frame rate.
- Fixed the local player model obstructing first-person previews and close offscreen shots, including when the player is sleeping.
- Live FFmpeg recording now uses GPU conversion to NV12 when available, with a BGRA fallback. Nearby offscreen cameras can reuse the main view’s shadow maps.
- Replay capture reuses item, entity and animation data to reduce allocations. Playback and export size the cache to the cast and prefetch pose pages to reduce repeated decoding in crowded scenes.
- Prevented replay block entities from reserving duplicate OpenAL sources for loops already present on the audio timeline.

<details>
<summary>提交明细 / Commit details · 1 commit</summary>

| 提交 / Commit | 作者 / Author | 改动 | Change |
| --- | --- | --- | --- |
| [`8c3a842`](https://github.com/vscn-studio/vs_director/commit/8c3a842f9aefd8cee777f16d5881d387f07a427c) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 新增 OBS 离屏构图预览，优化 FFmpeg 传输、回放录制、分页读取和循环音效处理 | Added OBS offscreen previews and optimized FFmpeg transfers, replay capture, page reads and loop audio |

</details>

## 1.0.4-pre.8 · 2026-12-18

[1.0.4-pre.7 → 1.0.4-pre.8 · 049965b...f8f0149](https://github.com/vscn-studio/vs_director/compare/049965bfb19bb0bffdfd75bd195e6446b7852ed9...f8f014915162fbcef6d9d77eca045c0f7988076c)

**贡献者 / Contributors** · [@TGU-HansJack](https://github.com/TGU-HansJack)

**中文**

- 未安装 VS Director 的服务器上可直接使用纯客户端功能。安装了模组的服务器默认也允许使用。管理员可在“设置 → 管理权限”中逐人关闭功能，或将服务端的 `AllowClientOnlyFeaturesByDefault` 设为 `false` 更改默认策略。远程区块加载等服务端功能仍需授权。
- 新回放采用 V3 容器，分开存储角色位置与姿态，支持按需读取。优化初始快照、录制卡顿后的恢复、时间轴关键帧采样和回放启动。
- 减少 OBS 离屏绘制的额外开销，修复离屏帧率较低时第三人称转身动作不连贯的问题。
- 改进语音片段在时间轴上的放置和空位提示，修复空白时间轴标签导致工作区绘制中断的问题。

**English**

- Client-only tools are available on servers without VS Director and enabled by default on servers running it. Administrators can disable individual tools per player under **Settings → Manage permissions** or set `AllowClientOnlyFeaturesByDefault` to `false` on the server. Remote chunk loading and other server features still require permission.
- New recordings use the V3 container with separate position and pose data for on-demand reads. Improved initial snapshots, recovery after capture stalls, keyframe sampling and replay startup.
- Reduced OBS offscreen rendering work and fixed discontinuous third-person turns at lower offscreen frame rates.
- Improved voice clip placement and feedback when a track lacks space. Fixed empty timeline labels interrupting workspace rendering.

<details>
<summary>提交明细 / Commit details · 21 commits</summary>

| 提交 / Commit | 作者 / Author | 改动 | Change |
| --- | --- | --- | --- |
| [`a03887a`](https://github.com/vscn-studio/vs_director/commit/a03887a4e724b1f15a28f985d5efe5c079f24932) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 改进语音片段在时间轴上的放置和编辑 | Improved voice clip placement and editing on the timeline |
| [`c3ffd7c`](https://github.com/vscn-studio/vs_director/commit/c3ffd7c0e096e3131bda21e6ce18cb4f1eb8538b) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 重构共用的时间轴绘制代码 | Refactored the shared timeline drawing code |
| [`6251642`](https://github.com/vscn-studio/vs_director/commit/62516426f4e7f596a7f6e4c9e9003a461ea6e61e) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 移除部分 Vintage Story 1.23 API 兼容代码 | Removed compatibility code for several Vintage Story 1.23 APIs |
| [`07cdc64`](https://github.com/vscn-studio/vs_director/commit/07cdc64c69741c32f4f934c07ee051e75b735cfb) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 在创作工作区显示绘制错误 | Made creation workspace rendering errors visible |
| [`a5efd5d`](https://github.com/vscn-studio/vs_director/commit/a5efd5dbbda5fa3031bc256366681ba320ba2c0a) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 为工作区 ImGui 绘制回调添加诊断信息 | Added diagnostics for workspace ImGui rendering callbacks |
| [`9764851`](https://github.com/vscn-studio/vs_director/commit/97648519c69956c61fa8e81a32b63fc1adb7867a) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 修复空标签导致时间轴绘制中断的问题 | Fixed empty timeline labels interrupting workspace rendering |
| [`3427507`](https://github.com/vscn-studio/vs_director/commit/34275073b12d925783101d08ba20997fa7ea1895) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 降低回放录制和 OBS 离屏渲染开销 | Reduced replay capture and OBS offscreen rendering overhead |
| [`3c9094f`](https://github.com/vscn-studio/vs_director/commit/3c9094f37d4134f31209538c626d24163aa162d1) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 减少回放采样数据编码时的内存分配 | Reduced allocations when encoding replay samples |
| [`4251c7f`](https://github.com/vscn-studio/vs_director/commit/4251c7f9bad4bc0ed337447445519d59d72a0747) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 优化回放原生状态数据的分页存储 | Optimized how replay pages store native state |
| [`0451656`](https://github.com/vscn-studio/vs_director/commit/0451656ce2340408fb126c723f2b651a1b52a947) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 保持不同离屏帧率下第三人称转身动作的连续性 | Preserved third-person turns across paced offscreen frames |
| [`eeb729e`](https://github.com/vscn-studio/vs_director/commit/eeb729ea425a42ef6d784b29e1680692e3431464) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 改进录制卡顿后的恢复并减少内存分配 | Improved recovery after capture stalls and reduced allocations |
| [`7e3896a`](https://github.com/vscn-studio/vs_director/commit/7e3896a2a90aa95071b6e330f629db4323149928) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 适配 Vintage Story 1.23 的浏览器打开接口 | Added support for the Vintage Story 1.23 browser API |
| [`af42dfc`](https://github.com/vscn-studio/vs_director/commit/af42dfc946f941c535f8bab7b0e217e235ce6ff9) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 优化回放快照调度和动画分页 | Optimized replay snapshot scheduling and animation pages |
| [`04e74b7`](https://github.com/vscn-studio/vs_director/commit/04e74b7942cad71d841036da3c1cdf80c7eff088) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 新增回放数据基准测试并修正初始快照时机 | Added replay data benchmarks and fixed initial snapshot timing |
| [`a79d6bc`](https://github.com/vscn-studio/vs_director/commit/a79d6bc9ee87d0d65dcce72ecb0f2601d485f5ed) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 复用回放录制缓冲区并引入 V3 容器 | Added pooled capture buffers and the V3 replay container |
| [`62bc1a2`](https://github.com/vscn-studio/vs_director/commit/62bc1a24e2e9ca9e2c2aac71f784c1847cae94e1) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 优化回放录制和 V3 格式转换 | Optimized replay capture and conversion to V3 |
| [`2c6e296`](https://github.com/vscn-studio/vs_director/commit/2c6e2968af27f25d0df0d75ec88a8d01beb40bd2) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 优化回放分页读取和录制时的扫描 | Optimized replay page reads and capture scans |
| [`85863db`](https://github.com/vscn-studio/vs_director/commit/85863db91f9c15a470508545064897e27d2a0108) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 优化回放元素的关键帧采样 | Optimized replay element keyframe sampling |
| [`c3fb3f9`](https://github.com/vscn-studio/vs_director/commit/c3fb3f9163e4d326d539910632a0648cd1e47aef) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 减少录制时重复创建角色标识的开销 | Avoided repeated actor key allocations during capture |
| [`4bb7e9b`](https://github.com/vscn-studio/vs_director/commit/4bb7e9bba9b39dcffa91939db8df7616a9b2334a) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 优化离屏视野剔除和回放启动 | Optimized offscreen culling and replay startup |
| [`f8f0149`](https://github.com/vscn-studio/vs_director/commit/f8f014915162fbcef6d9d77eca045c0f7988076c) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 默认开放纯客户端功能，允许管理员按服务器和玩家调整权限 | Enabled client-only tools by default with server-wide and per-player controls |

</details>

## 1.0.4-pre.7 · 2026-11-27

[1.0.4-pre.6 → 1.0.4-pre.7 · 246f2ec...049965b](https://github.com/vscn-studio/vs_director/compare/246f2ec12daf08c728298a14174b9f7810581769...049965bfb19bb0bffdfd75bd195e6446b7852ed9)

**贡献者 / Contributors** · [@TGU-HansJack](https://github.com/TGU-HansJack)

**中文**

- 新录制保存为单个带时间索引的 `.vsdreplay` 文件，跳转时直接读取目标片段。仍可打开旧版 `.vsdreplay.gz` 及其关联的时间轴编辑。
- 世界快照随玩家和摄影机移动，记录区块首次进入录制范围的时间。修复区块替换后历史地形恢复异常和跳转后角色动作残留的问题。
- 支持 FreeTrack 头部追踪，摄影机和头部运动可分组编辑。回放预设也可折叠、禁用或整组删除，编辑支持撤销和重做。
- 可录制麦克风旁白、导入 WAV、裁剪语音片段和调节音量，并可启用 RNNoise 降噪。

**English**

- New recordings use a single time-indexed `.vsdreplay` file for direct seeks. Existing `.vsdreplay.gz` recordings and their linked timeline edits remain readable.
- World capture follows the player and camera and records when each chunk first enters the capture area. Fixed terrain restoration after chunk replacement and lingering actor actions after seeks.
- Added FreeTrack head tracking with editable camera and motion groups. Replay preset groups can be collapsed, disabled or deleted together. Replay editing supports undo and redo.
- Added microphone voiceovers, WAV import, voice clip trimming, gain controls and optional RNNoise suppression.

<details>
<summary>提交明细 / Commit details · 4 commits</summary>

| 提交 / Commit | 作者 / Author | 改动 | Change |
| --- | --- | --- | --- |
| [`cd69fe9`](https://github.com/vscn-studio/vs_director/commit/cd69fe9cb8728392daedb76e03a3d0e23256b35d) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 修正 macOS 架构校验时的 lipo 参数顺序 | Corrected the lipo argument order for macOS architecture checks |
| [`9fc2bce`](https://github.com/vscn-studio/vs_director/commit/9fc2bce065ccbf9e958d6f2bbcb5cd8ee81412ef) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 新增分组头部运动录制，改进回放编辑与跳转后的状态恢复 | Added grouped head-motion recording and improved replay editing and state restoration after seeks |
| [`e80fc68`](https://github.com/vscn-studio/vs_director/commit/e80fc68a43ef699a2abc0bebff2d96ac5825e706) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 改进回放录制与导出、工作区界面和服务端权限 | Improved replay capture and export, workspace UI and server permissions |
| [`049965b`](https://github.com/vscn-studio/vs_director/commit/049965bfb19bb0bffdfd75bd195e6446b7852ed9) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 优化回放读取，新增语音编辑工具并更新工作区 | Optimized replay reads, added voice editing tools and updated the workspace |

</details>

## 1.0.4-pre.6 · 2026-11-23

[1.0.4-pre.5 → 1.0.4-pre.6 · 3f27f68...246f2ec](https://github.com/vscn-studio/vs_director/compare/3f27f68a66414e071991e781b41f36f6f33c235c...246f2ec12daf08c728298a14174b9f7810581769)

**贡献者 / Contributors** · [@TGU-HansJack](https://github.com/TGU-HansJack) · [@HanosThePlacid](https://github.com/HanosThePlacid)

**首次贡献 / First contribution** · [@HanosThePlacid](https://github.com/HanosThePlacid) · [PR #2](https://github.com/vscn-studio/vs_director/pull/2) · 回放摄影机预设库 / Replay camera preset library

**中文**

- 新增可搜索的回放预设库，支持收藏及最近使用记录。预设会在播放头处生成可继续编辑的轨道和关键帧。
- 支持切换时间轴镜头和自由摄影机、将摄影机移到玩家身后、缩放时间轴以查看整段录制。修复从自由视角捕获机位后镜头方向异常的问题。
- 补全简体中文翻译，使用系统字体补齐缺失的中文字形，并保留 FontSettings 的字体设置。
- 改进 macOS 和 Linux 的 OBS 插件打包，以及配套源码和许可证的校验。

**English**

- Added a searchable replay preset library with favourites and recent selections. Presets create editable tracks and keyframes at the playhead.
- Added controls to switch between shot and free cameras, move behind a player and fit the entire replay on the timeline. Fixed camera orientation when capturing a view from free look.
- Completed Simplified Chinese translations and added system font fallback for missing Chinese glyphs while preserving FontSettings preferences.
- Improved macOS and Linux OBS plugin packaging and verification of accompanying sources and licences.

<details>
<summary>提交明细 / Commit details · 6 commits</summary>

| 提交 / Commit | 作者 / Author | 改动 | Change |
| --- | --- | --- | --- |
| [`f51bed2`](https://github.com/vscn-studio/vs_director/commit/f51bed29f17966c76c0b99689ff6a6292e6dcc60) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 新增项目贡献指南 | Added contribution guidelines |
| [`8d2fd2e`](https://github.com/vscn-studio/vs_director/commit/8d2fd2e24c388b68815484ac04e9800144d78d0d) · [PR #2](https://github.com/vscn-studio/vs_director/pull/2) | [@HanosThePlacid](https://github.com/HanosThePlacid) | 新增回放摄影机预设库和配套时间轴元素 | Added the replay camera preset library and supporting timeline elements |
| [`65b099f`](https://github.com/vscn-studio/vs_director/commit/65b099fd4dea32472e7bf123fc25c25d24700ef6) · [PR #2](https://github.com/vscn-studio/vs_director/pull/2) | [@HanosThePlacid](https://github.com/HanosThePlacid) | 将捕获机位的俯仰角归一化到 −90° 至 90° | Normalized captured camera pitch to the range −90° to 90° |
| [`e206cc6`](https://github.com/vscn-studio/vs_director/commit/e206cc656dffb258ae3d60e0f524adb94e2e284c) · [PR #2](https://github.com/vscn-studio/vs_director/pull/2) | [@HanosThePlacid](https://github.com/HanosThePlacid) | 新增镜头切换、移到玩家身后和显示完整时间轴的按钮 | Added controls to switch cameras, move behind a player and fit the entire replay |
| [`f51964b`](https://github.com/vscn-studio/vs_director/commit/f51964bd8b30d474280e62b981ca83a26bcd6475) · [PR #2](https://github.com/vscn-studio/vs_director/pull/2) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 合并回放摄影机预设库和时间轴功能 | Merged the replay camera preset library and timeline features |
| [`246f2ec`](https://github.com/vscn-studio/vs_director/commit/246f2ec12daf08c728298a14174b9f7810581769) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 修复中文界面显示并改进 OBS 插件打包 | Fixed Chinese UI rendering and improved OBS plugin packaging |

</details>

## 1.0.4-pre.5 · 2026-11-21

[1.0.4-pre.4 → 1.0.4-pre.5 · 8fb3eb6...3f27f68](https://github.com/vscn-studio/vs_director/compare/8fb3eb66302ab0526dba94ae89b1d0a998b6e60b...3f27f68a66414e071991e781b41f36f6f33c235c)

**贡献者 / Contributors** · [@TGU-HansJack](https://github.com/TGU-HansJack)

**中文**

- 同一模组包可用于 Vintage Story 1.22.3 和 1.23.0-pre.1，适配回放序列化、摄影机视野、离屏地形可见性和工作区选取。
- 界面改用游戏默认文字字体，移除内置的 Noto Sans SC 字体文件。

**English**

- Added support for Vintage Story 1.23.0-pre.1 alongside 1.22.3 in one package, covering replay serialization, camera FOV, offscreen terrain visibility and workspace picking.
- Switched the interface to the game’s default text font and removed the bundled Noto Sans SC font.

<details>
<summary>提交明细 / Commit details · 2 commits</summary>

| 提交 / Commit | 作者 / Author | 改动 | Change |
| --- | --- | --- | --- |
| [`5000c3b`](https://github.com/vscn-studio/vs_director/commit/5000c3bf399f1ef10e3e8e27b03c61f27836800a) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 在保留 1.22 支持的同时适配 Vintage Story 1.23 | Added Vintage Story 1.23 compatibility alongside 1.22 |
| [`3f27f68`](https://github.com/vscn-studio/vs_director/commit/3f27f68a66414e071991e781b41f36f6f33c235c) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 改用游戏默认文字字体 | Switched to the game’s default text font |

</details>

## 1.0.4-pre.4 · 2026-11-20

[1.0.4-pre.3 → 1.0.4-pre.4 · aced76a...8fb3eb6](https://github.com/vscn-studio/vs_director/compare/aced76a91b7ed2e4518d10b19766efac6425c36c...8fb3eb66302ab0526dba94ae89b1d0a998b6e60b)

**贡献者 / Contributors** · [@TGU-HansJack](https://github.com/TGU-HansJack)

**中文**

- 服务端安装改为可选。客户端可使用个人机位、摄影机路径、已加载实体跟随、创作工作区、回放和视频导出。远程地形和跨区域跟踪仍需要服务端配合。
- 新增蓝图投影，可导入 Buildwright `.vsbp` 和原版建筑 `.json` 文件，预览、旋转或镜像投影，并通过 FFmpeg 导出 GIF 或 APNG。
- 扩展粒子编辑、角色定制、姿态和 IK 工具，支持成组操作关键帧。创作项目按世界隔离，工作区会记住面板布局。

**English**

- Made server installation optional. Personal cameras, paths, following loaded entities, creation tools, replays and video export work locally. Remote terrain and tracking still need server support.
- Added blueprint projections from Buildwright `.vsbp` and native schematic `.json` files. Projections support preview, rotation, mirroring and GIF or APNG export through FFmpeg.
- Expanded particle editing, actor customization, posing and IK tools. Added grouped keyframe operations, world-specific projects and persistent workspace layouts.

<details>
<summary>提交明细 / Commit details · 6 commits</summary>

| 提交 / Commit | 作者 / Author | 改动 | Change |
| --- | --- | --- | --- |
| [`ea235b2`](https://github.com/vscn-studio/vs_director/commit/ea235b229169df37e1a1a74d871545c6e2d35b38) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 改进创作动画、姿态工具和时间轴关键帧编辑 | Improved animation workflows, posing tools and timeline keyframe editing |
| [`e4ffd71`](https://github.com/vscn-studio/vs_director/commit/e4ffd7149af4ae997c23ab9dc12af3f46a240633) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 改进创作角色，隔离项目录制并限制项目的适用世界 | Improved creation actors, isolated project recordings and scoped projects to their worlds |
| [`6cb724d`](https://github.com/vscn-studio/vs_director/commit/6cb724d2cbb875f5f99590d740d40003b3cd4b01) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 扩展粒子编辑工具并改进创作预览 | Expanded particle authoring and improved creation previews |
| [`354fd21`](https://github.com/vscn-studio/vs_director/commit/354fd217d73f0d910fde773cf3d0915cb9ba2395) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 扩展粒子模块并统一工作区设置和面板 | Expanded particle modules and unified workspace settings and panels |
| [`ea32eee`](https://github.com/vscn-studio/vs_director/commit/ea32eee9743df398c2b7b857dcddaa04da5905af) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 新增蓝图编辑并调整创作工作区导航 | Added blueprint authoring and reorganized creation workspace navigation |
| [`8fb3eb6`](https://github.com/vscn-studio/vs_director/commit/8fb3eb66302ab0526dba94ae89b1d0a998b6e60b) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 支持纯客户端安装和个人机位 | Made server installation optional and added personal cameras |

</details>

## 1.0.4-pre.3 · 2026-11-11

[1.0.4-pre.2 → 1.0.4-pre.3 · 4fe12e8...aced76a](https://github.com/vscn-studio/vs_director/compare/4fe12e80fe4f671094ba0e1f270cd336fb0def4d...aced76a91b7ed2e4518d10b19766efac6425c36c)

**贡献者 / Contributors** · [@TGU-HansJack](https://github.com/TGU-HansJack)

**中文**

- 新增创作工作区，支持项目和模型编辑、角色动画、逆向运动学（IK）及表演录制。补充导入素材的使用权说明。
- 新增摄影机观察面板，支持环绕观察和方向指示。改进旋转角度跨越边界时的连续性、模型显示比例和预览方向。

**English**

- Added the creation workspace for project and model editing, actor animation, inverse kinematics (IK) and performance recording. Clarified usage rights for imported assets.
- Added a camera observation panel with orbit controls and an orientation gizmo. Improved rotation continuity across angle boundaries, model scale and preview orientation.

<details>
<summary>提交明细 / Commit details · 5 commits</summary>

| 提交 / Commit | 作者 / Author | 改动 | Change |
| --- | --- | --- | --- |
| [`64469a4`](https://github.com/vscn-studio/vs_director/commit/64469a4dcafaffb61d5fec928dd8ee7550f16302) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 修复角度跨界时的旋转跳变和世界空间中的模型尺寸 | Fixed rotation jumps at angle boundaries and corrected model scale in world space |
| [`b1be3c4`](https://github.com/vscn-studio/vs_director/commit/b1be3c486184fdfd89d5ba710ba8531c808a8e44) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 改进摄影机操控手柄、时间轴图标和预览朝向 | Improved camera gizmos, timeline icons and preview orientation |
| [`8b63585`](https://github.com/vscn-studio/vs_director/commit/8b6358576bedb5ef295a868a0c5b599fadf92426) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 新增可环绕观察、显示方向的摄影机观察面板 | Added a camera observation dock with orbit controls and an orientation gizmo |
| [`e854185`](https://github.com/vscn-studio/vs_director/commit/e85418575a1e6fd5b1363d989f8b71745187faa7) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 新增创作工作区、角色动画和表演录制 | Added the creation workspace, actor animation and performance recording |
| [`aced76a`](https://github.com/vscn-studio/vs_director/commit/aced76a91b7ed2e4518d10b19766efac6425c36c) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 说明导入素材的使用权并发布 pre.3 | Clarified usage rights for imported assets and released pre.3 |

</details>

## 1.0.4-pre.2 · 2026-11-09

[1.0.4-pre.1 → 1.0.4-pre.2 · 5f5b376...4fe12e8](https://github.com/vscn-studio/vs_director/compare/5f5b37600b3caa94a5ff7b2afd5f3fc32a632a49...4fe12e80fe4f671094ba0e1f270cd336fb0def4d)

**贡献者 / Contributors** · [@TGU-HansJack](https://github.com/TGU-HansJack)

**中文**

- 新增摄影机移动、旋转、枢轴调整和画面预览工具。数值字段支持拖动微调和直接输入。
- 修复摄影机方向问题，补齐发布包中的许可证和第三方声明。

**English**

- Added camera translation, rotation, pivot and preview tools. Numeric fields support drag adjustments and direct entry.
- Fixed camera orientation and included missing licences and third-party notices in release packages.

<details>
<summary>提交明细 / Commit details · 1 commit</summary>

| 提交 / Commit | 作者 / Author | 改动 | Change |
| --- | --- | --- | --- |
| [`4fe12e8`](https://github.com/vscn-studio/vs_director/commit/4fe12e80fe4f671094ba0e1f270cd336fb0def4d) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 新增摄影机编辑与预览，修正朝向并补全许可证 | Added camera editing and previews, corrected orientation and completed licence packaging |

</details>

## 1.0.4-pre.1 · 2026-11-09

[初始提交 / Initial commit · 5f5b376](https://github.com/vscn-studio/vs_director/commit/5f5b37600b3caa94a5ff7b2afd5f3fc32a632a49)

**贡献者 / Contributors** · [@TGU-HansJack](https://github.com/TGU-HansJack)

**中文**

- 仓库最早记录的版本。支持保存机位、自由摄影机、玩家与实体跟随，以及带关键帧、曲线和缓动的摄影机路径。
- 支持录制实体、动画、粒子、空间音频和方块变化，可在回放时间轴上编辑镜头和场景，并通过 OBS 或 FFmpeg 离屏录制。
- 重写回放曲线与摄影机运动计算，移除旧版 Studio 运行时，整理分发许可。

**English**

- The earliest version in this repository includes saved cameras, free movement, player and entity tracking, and camera paths with keyframes, curves and easing.
- Record entities, animation, particles, spatial audio and block changes. Edit shots and scenes on the replay timeline and record offscreen through OBS or FFmpeg.
- Reworked replay curves and camera motion calculations, removed the legacy Studio runtime and reviewed distribution licences.

<details>
<summary>提交明细 / Commit details · 1 commit</summary>

| 提交 / Commit | 作者 / Author | 改动 | Change |
| --- | --- | --- | --- |
| [`5f5b376`](https://github.com/vscn-studio/vs_director/commit/5f5b37600b3caa94a5ff7b2afd5f3fc32a632a49) | [@TGU-HansJack](https://github.com/TGU-HansJack) | 重写回放曲线和摄影机运动计算，移除旧版 Studio 运行时并检查分发许可 | Reworked replay curves and camera motion, removed the Studio runtime and reviewed distribution licences |

</details>
