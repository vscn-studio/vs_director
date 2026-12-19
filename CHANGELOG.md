# VS Director 更新日志 / Changelog

按 `modinfo.json` 中的版本号倒序排列。日期取自首次写入该版本号的提交。点击版本下方的链接可查看从上一版到本版的全部改动。首版链接指向仓库的初始提交。同一版本号下的测试包改动归入包含它们的下一个版本。

Versions follow `modinfo.json`, newest first. Each date marks the commit that first set that version. Each link compares the version with its predecessor. The earliest version links to the initial commit. Changes tested under an existing version number appear in the next version that includes them.

## 1.0.4-pre.9 · 2026-12-20

[1.0.4-pre.8 → 1.0.4-pre.9 · f8f0149...8c3a842](https://github.com/vscn-studio/vs_director/compare/f8f014915162fbcef6d9d77eca045c0f7988076c...8c3a842f9aefd8cee777f16d5881d387f07a427c)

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

## 1.0.4-pre.8 · 2026-12-18

[1.0.4-pre.7 → 1.0.4-pre.8 · 049965b...f8f0149](https://github.com/vscn-studio/vs_director/compare/049965bfb19bb0bffdfd75bd195e6446b7852ed9...f8f014915162fbcef6d9d77eca045c0f7988076c)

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

## 1.0.4-pre.7 · 2026-11-27

[1.0.4-pre.6 → 1.0.4-pre.7 · 246f2ec...049965b](https://github.com/vscn-studio/vs_director/compare/246f2ec12daf08c728298a14174b9f7810581769...049965bfb19bb0bffdfd75bd195e6446b7852ed9)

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

## 1.0.4-pre.6 · 2026-11-23

[1.0.4-pre.5 → 1.0.4-pre.6 · 3f27f68...246f2ec](https://github.com/vscn-studio/vs_director/compare/3f27f68a66414e071991e781b41f36f6f33c235c...246f2ec12daf08c728298a14174b9f7810581769)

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

## 1.0.4-pre.5 · 2026-11-21

[1.0.4-pre.4 → 1.0.4-pre.5 · 8fb3eb6...3f27f68](https://github.com/vscn-studio/vs_director/compare/8fb3eb66302ab0526dba94ae89b1d0a998b6e60b...3f27f68a66414e071991e781b41f36f6f33c235c)

**中文**

- 同一模组包可用于 Vintage Story 1.22.3 和 1.23.0-pre.1，适配回放序列化、摄影机视野、离屏地形可见性和工作区选取。
- 界面改用游戏默认文字字体，移除内置的 Noto Sans SC 字体文件。

**English**

- Added support for Vintage Story 1.23.0-pre.1 alongside 1.22.3 in one package, covering replay serialization, camera FOV, offscreen terrain visibility and workspace picking.
- Switched the interface to the game’s default text font and removed the bundled Noto Sans SC font.

## 1.0.4-pre.4 · 2026-11-20

[1.0.4-pre.3 → 1.0.4-pre.4 · aced76a...8fb3eb6](https://github.com/vscn-studio/vs_director/compare/aced76a91b7ed2e4518d10b19766efac6425c36c...8fb3eb66302ab0526dba94ae89b1d0a998b6e60b)

**中文**

- 服务端安装改为可选。客户端可使用个人机位、摄影机路径、已加载实体跟随、创作工作区、回放和视频导出。远程地形和跨区域跟踪仍需要服务端配合。
- 新增蓝图投影，可导入 Buildwright `.vsbp` 和原版建筑 `.json` 文件，预览、旋转或镜像投影，并通过 FFmpeg 导出 GIF 或 APNG。
- 扩展粒子编辑、角色定制、姿态和 IK 工具，支持成组操作关键帧。创作项目按世界隔离，工作区会记住面板布局。

**English**

- Made server installation optional. Personal cameras, paths, following loaded entities, creation tools, replays and video export work locally. Remote terrain and tracking still need server support.
- Added blueprint projections from Buildwright `.vsbp` and native schematic `.json` files. Projections support preview, rotation, mirroring and GIF or APNG export through FFmpeg.
- Expanded particle editing, actor customization, posing and IK tools. Added grouped keyframe operations, world-specific projects and persistent workspace layouts.

## 1.0.4-pre.3 · 2026-11-11

[1.0.4-pre.2 → 1.0.4-pre.3 · 4fe12e8...aced76a](https://github.com/vscn-studio/vs_director/compare/4fe12e80fe4f671094ba0e1f270cd336fb0def4d...aced76a91b7ed2e4518d10b19766efac6425c36c)

**中文**

- 新增创作工作区，支持项目和模型编辑、角色动画、逆向运动学（IK）及表演录制。补充导入素材的使用权说明。
- 新增摄影机观察面板，支持环绕观察和方向指示。改进旋转角度跨越边界时的连续性、模型显示比例和预览方向。

**English**

- Added the creation workspace for project and model editing, actor animation, inverse kinematics (IK) and performance recording. Clarified usage rights for imported assets.
- Added a camera observation panel with orbit controls and an orientation gizmo. Improved rotation continuity across angle boundaries, model scale and preview orientation.

## 1.0.4-pre.2 · 2026-11-09

[1.0.4-pre.1 → 1.0.4-pre.2 · 5f5b376...4fe12e8](https://github.com/vscn-studio/vs_director/compare/5f5b37600b3caa94a5ff7b2afd5f3fc32a632a49...4fe12e80fe4f671094ba0e1f270cd336fb0def4d)

**中文**

- 新增摄影机移动、旋转、枢轴调整和画面预览工具。数值字段支持拖动微调和直接输入。
- 修复摄影机方向问题，补齐发布包中的许可证和第三方声明。

**English**

- Added camera translation, rotation, pivot and preview tools. Numeric fields support drag adjustments and direct entry.
- Fixed camera orientation and included missing licences and third-party notices in release packages.

## 1.0.4-pre.1 · 2026-11-09

[初始提交 / Initial commit · 5f5b376](https://github.com/vscn-studio/vs_director/commit/5f5b37600b3caa94a5ff7b2afd5f3fc32a632a49)

**中文**

- 仓库最早记录的版本。支持保存机位、自由摄影机、玩家与实体跟随，以及带关键帧、曲线和缓动的摄影机路径。
- 支持录制实体、动画、粒子、空间音频和方块变化，可在回放时间轴上编辑镜头和场景，并通过 OBS 或 FFmpeg 离屏录制。
- 重写回放曲线与摄影机运动计算，移除旧版 Studio 运行时，整理分发许可。

**English**

- The earliest version in this repository includes saved cameras, free movement, player and entity tracking, and camera paths with keyframes, curves and easing.
- Record entities, animation, particles, spatial audio and block changes. Edit shots and scenes on the replay timeline and record offscreen through OBS or FFmpeg.
- Reworked replay curves and camera motion calculations, removed the legacy Studio runtime and reviewed distribution licences.
