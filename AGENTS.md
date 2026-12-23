# AGENT.MD — SubFusion 工程事实

面向维护者与 AI 编码代理。只保留当前源码可验证的事实；旧版本经历、未实施方案和通用建议不在此重复。实现与本文不一致时以代码为准，并同步修订本文。

## 1. 项目、运行环境与边界

- **SubFusion v2.7.0**：Windows x64 本地媒体工具，WinUI 3 桌面应用。目标框架 `net8.0-windows10.0.19041.0`，最低系统 Windows 10 1809（10.0.17763）；清单声明 `requireAdministrator`（启动请求 UAC）。
- 四个独立媒体模块：**字幕合并 / 视频合并（含批量合并与无损组合整理）/ 视频裁剪 / 视频压制**；外加统一任务中心。Core 内业务逻辑相互独立，只共享工具定位、进程、探测、校验、命名与落盘基础设施。
- 运行时只依赖外部 `ffmpeg`、`ffprobe`（不内嵌）。硬字幕需 ffmpeg 带 `libass`；HDR→SDR 合并需 `zscale`、`tonemap`。章节直接写 ffmetadata，不需要 MKVToolNix。
- 工具定位顺序（`ToolLocator`）：配置 `ffmpeg`/`ffprobe` → 环境变量 `FFMPEG_PATH`/`FFPROBE_PATH` → 程序目录及 `bin/` → `ffmpeg/bin/` → `PATH` → `C:/ffmpeg/bin`、`D:/ffmpeg/bin`、`C:/Program Files/ffmpeg/bin`。
- 视频扩展名：`mp4 mkv mov m4v avi wmv flv f4v webm ts m2ts mpg mpeg vob`；文本字幕：`srt ass ssa vtt`；图形字幕：`sup sub`。
- 应用自包含 .NET 8 与 Windows App SDK；仍要求系统已安装可用的 ffmpeg。运行日志仅在 UI 内，未处理异常写 `%TEMP%\subfusion_crash.txt`。

## 2. 源码地图与分层

```text
src/SubFusion.Core/      net8.0；Models / Services / Matching / Media / Merge / Trim / Compress / Chapters
src/SubFusion.App/       WinUI 3；App.xaml(.cs)、Views(MainWindow,SubtitleTrackDialog)、Pages、ViewModels、Services、Styles
src/SubFusion.SelfTest/  net8.0 控制台，只引用 Core；Program.cs、MatchingTests.cs、Reference/reference.json
tools/                   图标生成/检查脚本；assets/app-icon.png 为图标母版；docs/ 为调研背景，不是当前行为规范
```


- 任务入口：`BatchProcessor.RunAsync(BatchRequest, CancellationToken)`、`VideoMergeTask.RunAsync/AnalyzeAsync/ProbeAsync`、`BatchMergeRunner.RunAsync`、`VideoTrimTask.RunAsync`、`VideoCompressTask.RunAsync`。参数是明确 Options 对象，结果是含状态/阶段/诊断/提示的对象。
- Core 不引用 UI；ViewModel 不引用 WinUI/WinRT 类型，只经 `IUiServices` 调用平台能力。兼容性、命令、章节、输出校验均由 Core 给出，页面不重新实现。
- 合并/批量/裁剪/压制任务用 `IProgress<T>` 上报；`MergeProgress` 含阶段、百分比、速度、ETA。进度回调可来自后台线程，VM 必须经 `IUiServices.RunOnUiThread` 投递。

## 3. 构建、测试、发布

```powershell
dotnet build SubFusion.sln -c Release --no-incremental
dotnet run --project src/SubFusion.SelfTest/SubFusion.SelfTest.csproj -c Release -- --skip-e2e
dotnet run --project src/SubFusion.SelfTest/SubFusion.SelfTest.csproj -c Release
dotnet run --project src/SubFusion.App/SubFusion.App.csproj
dotnet publish src/SubFusion.App/SubFusion.App.csproj -c Release -o dist/SubFusion
dotnet publish src/SubFusion.App/SubFusion.App.csproj -c Release -p:PublishProfile=SingleFile --nologo
```

- 当前基线已实测（.NET SDK 10.0.403，目标仍 net8.0；完整 ffmpeg/ffprobe）：构建成功，**0 Error、3 条既有 WMC1506**（`SubtitleTrackDialog.xaml` 的 OneWay 绑定通知警告）；`--skip-e2e` **784/784 通过**；完整自检 **798/798 通过**（G/H 等用例现场用 lavfi 生成素材）。以实测为准，既有警告不代表新增回归。
- `SelfTest` 是唯一测试入口，分组 A–W 覆盖冻结逻辑等价、字幕真实编码/匹配语料、界面静态约束、竞态与健壮性、合并/章节/校验/少数派重编码、裁剪/压制/批量合并、命名与进度终态等；`--skip-e2e` 只跳过真实编码组。
- `Reference/reference.json` 是 Python 旧版的冻结基准；不要为了让失败用例变绿而改基准。对应旧 `SubtitleMatcher`、`NameNormalizer`、`OutputPlan.ExpectedSubs` 语义也不能随意改。
- 自检若报临时目录 `UnauthorizedAccessException`，把 `TMP`、`TEMP` 设为工作区内的 **Windows 绝对路径**再运行。改源码后怀疑增量构建陈旧时用 `--no-incremental`。
- `启动.bat` 每次先以 Release 目录方式发布，再启动 `dist\SubFusion\SubFusion.exe`（不再优先单文件版）。
- 依赖：`Microsoft.WindowsAppSDK.WinUI`、`Microsoft.WindowsAppSDK.DWrite` 均 **2.6.5**，`CommunityToolkit.Mvvm` **8.3.2**；`TreatWarningsAsErrors=true`，C# 12。不要换回 `Microsoft.WindowsAppSDK` 元包（会带入本项目未用的 AI/ML/Search/Widgets 原生库）；DWrite 是 WinUI 文字链必需，不能删。
- 单文件发布 `-p:PublishProfile=SingleFile` → `dist/SingleExe/SubFusion.exe`，约 70 MiB。`SingleFile.pubxml`：`SelfContained=true`、`RuntimeIdentifier=win-x64`、`PublishSingleFile=true`、`IncludeAllContentForSelfExtract=true`、`IncludeNativeLibrariesForSelfExtract=true`、`EnableCompressionInSingleFile=true`、`EnableMsixTooling=true`、`WindowsPackageType=None`、`WindowsAppSDKSelfContained=true`；未启用裁剪/R2R（还有运行时 `{Binding}`）。`Directory.Build.props` 仅在 SingleFile 下让被引用项目嵌 PDB。保留 NETSDK1244 定向抑制。
- `IncludeXamlArtifactsInPublish` 是目录/单文件共用且**无条件**的 target，必须位于 `_ComputeFilesToBundle;ComputeFilesToPublish` 之前：加入全部 `.xbf` 到 `ResolvedFileToPublish`，并移除其中的源 `.xaml`；两者同进 bundle 会导致 WinUI 启动时 `XamlParseException`。PRI 固定名 `resources.pri`（`ProjectPriFileName`），避免 EXE 改名后找不到资源。不要退回 `SubFusion.pri`。
- 图标唯一母版 `assets/app-icon.png`。修改后运行 `python tools/make_icons.py` 生成 `app.ico` 与 `src/SubFusion.App/Assets/app-icon.png`，再发布。三个出口缺一不可：csproj `<ApplicationIcon>..\..\app.ico`（PE 文件图标）、`MainWindow` 的 `AppWindow.SetIcon("Assets/app.ico")`、XAML 标题栏 `ms-appx:///Assets/app-icon.png`。
- 版本/标题同步点：`Constants.AppVersion` 与 `SubFusion.App.csproj` 的 `<Version>/<FileVersion>`。

## 4. GUI 与运行时验收钩子

- 七个入口（`ShellViewModel.PageTitles`）：`subtitle` 字幕合并（默认）、`merge` 视频合并、`batch` 批量合并、`trim` 视频裁剪、`compress` 视频压制、`tasks` 任务中心、`settings` 设置。`ShellViewModel` 持有全部 VM；`NavigationRequested` 由 `MainWindow.NavigateTo` 映射页面。`MainWindow` 构造期间先设 `App.ActiveShell` 再初始化页面导航。
- 自绘标题栏、Mica `BaseAlt` 背景、`NavigationThemeTransition`；默认窗口 **1180×780 DIP**，按 DPI 换算并居中，最小尺寸不超过工作区，工作区装不下默认尺寸时才最大化。主题 `system/light/dark` 经 `ThemeService.Apply(Root.RequestedTheme)`；颜色只走 `Styles/Theme.xaml` 语义资源。
- 提升进程里 WinRT picker 可能 `E_ACCESSDENIED`，因此 `ClassicDialogs.IsElevated()` 时用经典 Win32 对话框。异步 fire-and-forget 经 `CrashGuard.FireAndForget`。窗口关闭防重入：`_closing` 拦重复确认，`_closingWindow` 丢弃迟到的 UI 回调。
- 以下命令行只供验收/复现，正常启动不触发：
  - `--smoke`：窗口加载后写 `%TEMP%\subfusion_smoke.txt` 并退出 0。
  - `--ui-report`：遍历 `subtitle merge trim compress tasks settings` 与三套主题，写 `%TEMP%\subfusion_ui.txt`（不含 `batch`）。可加 `--resize WxH`。
  - `--merge-e2e <目录>`、`--subtitle-e2e <目录>` → `%TEMP%\subfusion_merge_e2e.txt`、`subfusion_subtitle_e2e.txt`。
  - `--trim-e2e <视频>`、`--compress-e2e <视频>` → `%TEMP%\subfusion_trim_e2e.txt`、`subfusion_compress_e2e.txt`。
  - `--subs-dialog-e2e <目录>`：真实创建字幕轨对话框并强制布局，写 `%TEMP%\subfusion_subs_dialog_e2e.txt`；用于抓只在模板实例化时暴露的 XAML 资源错误。
  - `--dir <目录>`：按拖放入口导入；`--page <tag>`：指定启动页。

## 5. 字幕合并

- 流程：收集/去重排序与探测 → 自动匹配 → 准备字幕（编码/结构/硬字幕工作副本）→ `CommandBuilder.BuildCommand` → ffmpeg 进度 → 可选 `OutputVerifier.VerifyOutputAsync` → 可选替换源。无启用字幕的任务跳过；探测失败则补探测，仍失败明确报错，不带错误前提构造命令。
- 软字幕：视频默认 `copy`、音频默认 `copy`；可保留源字幕与元数据、保留原视频以外的流。MKV 字幕码流 `copy` 保留 ASS 特效；MP4 将文本字幕转 `mov_text`，跳过不兼容的图形字幕；每条轨可设语言、标题、`default/forced` disposition。硬字幕：文本轨经 `subtitles` 滤镜叠加（`hard_multi=true` 全部，否则第一条），强制视频重编码（请求 `copy` 时改 `libx264`），图形字幕跳过。硬字幕每任务独立 `hard/<uid>_<guid>` 工作目录与 ASCII 副本，防止并发覆盖。
- 文本字幕自动探测编码并转 UTF-8（候选含 UTF-8、GB18030、Big5、Shift-JIS、EUC-JP/KR、CP1252、UTF-16，注册 `CodePagesEncodingProvider`）；缺少 `[Script Info]` 的 ASS/SSA 即使关闭转码也先修复。`ConvertResult.Failed`/`Error` 是失败，必须跳过该轨；不能当“已是 UTF-8”，也不能把失败轨计入待删除源字幕。
- **自动匹配 v2 默认开启**（`match_engine_v2=true`），旧版 `SubtitleMatcher.Match` 保留为可切回路径；v2 必须走 `Matching`，回归语料在 `MatchingTests.cs`（V/W 组），不要改变旧引擎供冻结基准使用的语义。
  - `MediaNameParser` 解析相对路径+文件名：标题/别名、年份、季集/多集、发布组、片源、分辨率、编码、容器、CRC、语言集合（保留 chs/cht 等原始标签）、目录季号先验。空字段是“无证据”，硬否决只在双方都解析到值时生效。
  - 打分是整数证据和。身份：同名 +400、同词集 +250、相似度 ≥0.90 +200（词集相同不再加）、0.75–0.90 +100、季集一致 +400、仅集号一致 +150、同年 +50、同语言 +10。片源：同发布组 +40、同分辨率/来源各 +20、同视频/音频编码各 +10。惩罚：分辨率冲突 −150、片源冲突 −60、发布组冲突 −40；同文字系且标题相似度 <0.75 再 −400（跨文字系不罚）。时长：差 ≤1s +500、≤5s +300、≤30s +120。内置等价发布组：lol↔dimension、asap↔immerse↔fleet、avs↔sva、psa↔psarips。
  - 硬否决：已知季号冲突；双方集号集合无交集；电影/剧集类型冲突；已知年份差 ≥2；测得时长差 >120s。否决分 0。
  - 每条字幕取最高分与**不同视频**的次高分，`Margin = 最优 − 次优`。标准档（默认）：`AutoScore=400, AutoMargin=150, SuggestScore=250`；严格 `600/250/400`；宽松 `300/80/180`。达自动且间隔够 → 自动；只达 Suggest → 列入「疑似匹配」，用户确认/忽略，不自动挂；否则未匹配。
  - 实际分配是**按分数降序贪心占槽**（并列按目录更近、再按路径），不是 min-cost flow。槽为 `(视频, 集号列表, 语言原始标签)`；`oneSubPerVideo=false` 时同视频同集可保留不同语言/简繁，多字幕抢同槽落败者降级为疑似。v2 UI 同时用文本字幕最后时间码估计时长，ffprobe 回来 300ms 合并后复核：仅对已挂载且双方时长已知、差 >120s 的自动撤销并写日志。
  - 旧引擎仍用相似度 + 阈值。`SubtitleMatcher.MatchAuto(useV2:false, threshold)` 走旧版；v2 下旧阈值仅兼容映射（≥0.85 严格、≤0.60 宽松、其余标准）。默认 `threshold=0.72`。
- 输出路径 `stem + suffix + 扩展名`（`container=same` 保留源扩展名）；若与源视频相同则改用 `_sub`（或指定后缀）临时名，绝不直接覆盖输入视频。`overwrite` 默认 **true**，为 true 时 ffmpeg 带 `-y`；字幕模块并不像合并/裁剪/压制那样对所有已存在目标统一自动改名。
- `replace_source` 默认 false。只有输出仍在源视频目录、结果非空、目标无关文件不冲突才尝试：先改名到原视频同名最终路径（同容器即覆盖自身），再删除原视频与确实合并进结果且同目录的原始字幕。`verify=true` 时必须 `VerifyOk==true`；`verify=false` 时仅在源体积已知且输出体积 ≥ 源 50% 时允许删除；`verify=true` 但 ffprobe 不可用导致未实际校验（`VerifyOk=null`）会保留原件。删不掉只记日志，不把已成功结果判失败。
- 文件角色/预期流由 `CommandBuilder` 给出的 `OutputPlan` 决定；`ExpectedSubs` 冻结不能随意改，硬字幕退化复制源字幕用 `SubsFromSource/SubsSourceKnown` 分支。所有命令输出路径必须是最后一个参数；校验失败结果要区分“已检测到异常”与“未能检测”。

## 6. 视频合并

- `VideoMergeTask` 持有 `FfmpegTools`；`AnalyzeAsync` 只探测并返回兼容性，不产出文件；`RunAsync(options, progress?, token)` 返回 `MergeResult`（Completed/Failed/Cancelled，输出、章节、Notices、Diagnostics、DeletedSources 等）。
- `VideoMergeOptions` 默认：容器 `mkv`、允许重编码、`PartialReencode=true`、`AutoFallbackOnFailure=false`、`SalvageTruncatedInputs=true`、MKV 自动章节、输出校验、不删源；`Contain`、自动分辨率/帧率/音频；CRF20/preset medium、AAC192k；App 持久化 `merge_follow_source_dir=true`（默认跟列表首个视频所在目录，固定目录仅关闭跟随后生效）。App 的合并编码器配置为空/`libx264`/`libx265`。
- **兼容性唯一入口 `CompatibilityAnalyzer.Analyze`**，逐项对比：视频编码/Profile、分辨率、像素格式、有效帧率（容差 0.01）、时间基准、SAR（空/0:0/0:1 当 1:1）、色彩空间/传递/原色/范围、HDR 格式、视频流数；各音频轨编码/采样率/声道数/布局/轨道数；容器族。`MergeReason.Fix` 分 `Remux` 与 `Reencode`：时间基准差异和 H.264/HEVC 的无损帧率差异可重封装；`BitstreamFrameRateCodecs`（mpeg4、mpeg2video、mpeg1video、msmpeg4v2/v3、vc1、wmv3、flv1、h263、rv30/rv40、theora）帧率写在码流头，帧率差必须重编。不要简化成只看编码/分辨率或一律重编；新增编码同步清单与 G 组。
- 引擎执行顺序：校验（输出不能等于任一输入、有视频流、已知时长等）→ 自动避让目标名（固定 `OutputNaming.Unique`，绝不覆盖）→ 每任务独立临时目录 → 探测 → `InputIntegrity` 检查截断 → 兼容性 → 选择路径 → 拼接/写章节 → 实测输出校正章节 → 校验 → 临时目录移入最终路径 → 可选删源 → finally 清临时目录。临时目录优先级：用户指定 → 与输出不同卷时优先输出目录下 `.subfusion-temp-*` → 系统临时目录。最终搬运同卷改名、跨卷带进度复制并报字节数。
- 四种执行策略：① `CanStreamCopy` 直接 concat `-c copy`；② `CanRemuxOnly`（所有原因均可 Remux）逐段无损重封装到统一时基再拼；③ `NeedsReencode` 且允许重编：默认尝试少数派重编码；④ 不可无损且 `AllowReencode=false` 直接失败并列出原因。无损失败自动全量重编仅在 `AutoFallbackOnFailure=true` 且方案为视频 copy 时触发（默认关）。
- **少数派重编码**：`PartialReencodeAnalyzer` 选最大的可无损兼容子集为保留段，其余重编；目标参数由 `MergePlan.CreateForPartial` 取**保留段**（不是全体最大值）。重编段与保留段全部经 `BuildRemuxCommandForFile` 重封装成统一 MKV/时基（保留段仍 `-c copy`）；只探测即将拼接的 `segmentPaths` 核实，失败则撤回先前的“保留 N 段”提示，自动执行全量重编码。重编结果必须是实际探测一致，不靠宽容。
- 重编码：目标宽高/帧率默认取输入最大并偶数对齐（用户指定奇数宽高在 Validate 拒绝）；像素格式默认 10bit/HDR → `yuv420p10le`，否则 `yuv420p`；编码器默认按首段同族：HEVC→`libx265`，mpeg4/mpeg2video 保留原族（`-q:v`），其余 `libx264`。FFmpeg 能力缺失时 libx265/nvenc 回退 libx264。`-c:a` 默认 aac，采样率取最高封顶 48000，声道取最多封顶 5.1（mono/stereo/5.1），码率默认 192k。`AudioStrategy.Auto/Copy` 且直接 copy 时音频 copy；`Reencode` 强制重编。多音轨只保留第一轨并提示；部分无音轨时重编段用 `anullsrc` 补静音 + `-shortest`；全无音轨输出无音轨并提示。正常情况下章节随首次 concat 写入，实测时间轴漂移或回读不到时再由 `ChapterWriter.ApplyAsync` 补齐。
- 适配滤镜（`MergePlan.BuildVideoFilter`）：先按显示空间消歧非方形像素（`scale=trunc(iw*sar/2)*2:ih` → `setsar=1`），`Contain` 等比缩小+pad、`Cover` 等比放大+crop、`Stretch` 拉伸；必要时压回目标存储尺寸并写回 SAR。不要把容器侧 `-aspect` 当修正手段（它会覆盖滤镜 `setsar`）。
- HDR：仅重编码时处理。HDR/SDR 混合输入触发 `zscale` 线性化 → `tonemap=hable` → BT.709；纯 HDR 用滤镜 `setparams` 标 bt2020/smpte2084，SDR 标 bt709；不要只靠容器侧 color 选项。视频颜色标记写入以 `setparams` 为准。压制的 HDR 不执行转换（另见第 9 节）。
- 截断输入：`InputIntegrity` 扫包；`ReadableKnown=false` 或 `KeepSeconds<=0` 必须拒绝收尾，不能把“未知”当截断或按 0 秒修。`SalvageTruncatedInputs=true` 仅在临时目录按可读范围收尾、重新探测替换 bundle，再参与兼容性和章节；`false` 直接失败。所有段时长必须 >0，否则探测阶段拒绝（否则进度、章节和时长校验一起失真）。
- 校验阶梯（`VerifyOutput`）：流数量/非空/编码/采样率/目标分辨率/时长断言（`OutputVerifier.CheckDuration`，容差取 2% 与若干帧较大者）→ 每个预测接缝 `CheckSeamsAsync` 定点解码 → `CheckIntegrityAsync` 头尾 → `CheckContentEndAsync` 确认声明时长后有数据。章节存在时回读比对并 `ChapterTimeline.Validate`。解码错误过滤集中在 `OutputVerifier.IsNoiseLine`：`[null @]`/`[out#0/null @]` 的输出侧时间戳噪声及 `Last message repeated` 不能当损坏，但真实解码错误不能吞。当前删源前不是重跑全片 `CheckFullDecodeAsync`；测到输出字节数等于刚通过校验的临时文件，并在最终路径做 `CheckSampledDecodeAsync` 的均匀多窗口（约 6–16 个）解码，失败保留源。任何校验失败都不落最终路径、不删源；临时输出在校验通过后才移动。
- Notices 在失败结果中也要保留（多音轨只取第一轨、部分无音轨等）；部分重编码核实失败回退时撤回旧的“已保留”提示；删源后仅删除成功项进入 `DeletedSources`。
- **无损组合整理**：`MergeGrouping` 复用兼容性分析做贪心组合，`GroupFolderPlan/Exporter` 按组移动到名称避让后的独立文件夹，不重编码。导出成功须 `FilesMoved>0`；取消时只删空目标目录，已搬文件保留。`MergeGroupingResult.MatchesInputs` 只校验组内文件仍是当前输入子集，落单文件被拒绝不算输入变化；界面不一致时先按当前输入重算。
- 章节：`VideoMergeOptions.ChaptersEnabled` 只在 `mkv && AutoChapters` 为真。默认每输入一章，标题取文件名去扩展（`ChapterTitles` 非空项优先）；`ChapterTimeline.Build` 依累计段时长归一化到成品实际时长，首章 0、终章成品结尾、毫秒对齐且严格递增。正常在 concat 时以临时 ffmetadata 直接嵌入（`-map_chapters` + copy），随后实测输出时长重建、回读与预期容差 80ms；有漂移才用 `ChapterWriter.ApplyAsync` 剥离旧章节并写新章（全程 copy，不重编码）再回读；回读为空不能拿预期值冒充实际。`ChapterWriter.BuildMetadata` 负责 ffmetadata 转义。

## 7. 批量合并

- `BatchFolderPlanner.Scan(parent, container)` **只读磁盘**：仅父目录第一层可见真实子文件夹（忽略点开头、隐藏、junction/符号链接），每个文件夹只取本层视频（不递归），文件名自然排序；≥2 个才生成计划，<2 个分别记为 `SingleVideo`/`NoVideo`/`DeeperOnly`，根目录散装视频只计数并提示。计划/跳过均自然排序。
- 成品写父目录，名取子文件夹名（已带视频扩展则先去掉重复），扩展由容器决定（`mp4` 否则 `.mkv`），重名由引擎避让。`BatchMergeRunner` 逐个复用 `VideoMergeTask`，每文件夹 clone 模板，只换 Inputs/OutputPath，并重置章标题为本次文件名；单个失败/异常隔离继续，取消停止后续并保留已有结果；总进度按完成文件夹数折算。
- App 默认批量配置：`batch_container=mkv`、空编码（自动）、CRF20/medium、允许重编、校验开、**`batch_delete_source=true`**（批量归档明确选择加入的默认行为，仍受引擎校验通过前置条件约束）。单次合并的 `merge_delete_source` 默认是 false，两者不可混淆。

## 8. 视频裁剪

- `TrimMode.Copy` 默认无损码流复制，起点吸附到**不晚于请求的最近关键帧**（无容差，实际起点可能更早，结果展示 `ActualStart/Snapped`）；终点不要求关键帧，按请求并在文件时长范围内收敛。`TrimMode.Precise` 只重编所选区间，切点精确到帧。
- 命令唯一出口 `TrimCommandBuilder.Build`：`-ss` 位于 `-i` 前做输入快速定位（Copy 依赖已扫描的 `KeyframeIndex.SnapToKeyframe`）；以 `-t 时长` 而非 `-to`；视频取 `0:v:0`，音频有则取 `0:a:0`，多音轨只留第一轨并提示；`-map_chapters -1` 不继承错位章节；`-avoid_negative_ts make_zero` 避免 MP4 负时间戳使音频前移；MP4 使用 `+faststart`。
- Precise 视频与音频**一起重编**（仅视频重编+音频 copy 会在部分素材产生约 1.4s 错位且退出 0）；视频编码器走共享 `VideoEncoder.Classify/AppendPreset/AppendQuality/AppendHardwareProfile`，音频默认 AAC 192k。`Copy` 仅旋转元数据或流复制，不重编码画面；MP4 文本字幕单独转 `mov_text`，图形字幕与 MP4 不兼容需避开或关闭保留。
- `RotationPlan.Create`：Copy 模式写 `-display_rotation <源角度+请求角度>` 元数据（`-display_rotation` 是绝对值，需先合成），像素未动；Precise 模式仅用 `transpose` 烘焙进像素，不同时写旋转元数据，默认不改旋转也保留源显示方向。`-display_rotation` 必须放在 `-i` 前。
- `KeepSubtitles` 默认 false：字幕时间轴不会随裁剪重算，开启时提示可能不同步；MP4 图形字幕提前拒绝。
- 区间终点统一走 `VideoTrimOptions.NormalizeRange(sourceDuration)`（收敛到实际时长），Validate/构建/引擎/UI 共用；Validate 另要求起点非负、时长至少 0.1s、输出不等于输入。引擎默认 `VerifyOutput=true`：校验时长、流结构、头尾解码及音画同步（`AvSyncProbe` 对比源/输出首包偏移；`SyncToleranceSeconds=0` 按素材帧长自动算容差，任一侧探测失败只标未核实）。先渲染到任务专属 `TempRenderPath`（TempDirectory 优先），全过才 `FileMover.MoveAsync`；失败/取消只删临时文件，不碰最终路径原文件。

## 9. 视频压制

- 独立 `VideoCompressEngine`。默认 H.264/mp4、`EncoderPreference=auto`、Quality CRF23、码率2500kbps、Resize=`None`（LongEdge 值默认1080）、帧率0不改、重编 AAC192k、HardwareDecode/VerifyOutput=true、KeepSubtitles=false；App 可设容器 mkv/mp4、视频格式 H264/Hevc、偏好 auto/software/hardware、硬件后端空/Amf/Nvenc/Qsv。
- 编码器真实可用性唯一入口 `VideoEncoder.ProbeAsync`：先查 `ffmpeg -encoders` 候选，再实际用 `lavfi color` 编 **3 帧 320×240** 到 `-f null -`，退出 0 才可用；不能用列表存在代替，也不能用小尺寸（AMF HEVC 小尺寸会误判）。候选顺序 h264_amf/hevc_amf → h264_nvenc/hevc_nvenc → h264_qsv/hevc_qsv → libx264/libx265。结果按 ffmpeg 完整路径缓存，完整成功后才写缓存，`ClearProbeCache()` 供测试/工具变化重置。`Select` 过滤编码格式与 AllowedBackends：software 只选 CPU；hardware 只选硬件，不可用返回 null（失败不降级）；auto 优先硬件，初始不可用回落软件；auto 运行中硬件首次失败换同格式 CPU 重试一次，并提示原因。指定 EncoderOverride 不可用则记诊断回落自动；限定后端不可用且非 software 会提示并转 CPU。
- 编解码参数必须走 `VideoEncoder`，禁止各处自拼：软件 `-preset <x264 preset> -crf N`；质量模式硬件先 `HardwareQp=clamp(CRF+6,0,51)`：AMF `-quality {speed|balanced|quality} -rc cqp -qp_i/p/b`；NVENC preset 映射 speed→p2/balanced→p4/quality→p6，`-rc constqp -qp`；QSV `-global_quality`，preset fast/medium/slow。码率模式：软件 `-b:v/-maxrate/-bufsize`；AMF `-rc vbr_peak -b:v -maxrate`；NVENC `-rc vbr -b:v -maxrate`；QSV `-b:v -maxrate`。硬件输出 profile `high`(H264)/`main`(HEVC)，不能把 x264 preset 或 AMF `-quality` 混传给别家。
- `HardwareDecode=true` 且实际选硬件编码时命令带 `-hwaccel d3d11va`；若该次编码失败，删除临时文件并关闭硬解重试同一编码器一次。自动模式 CPU 回退只在硬编本身失败后发生，不能把仅 hard/software 偏好改写成自动。
- `CompressCommandBuilder`：映射 `0:v:0`、有音频 `0:a:0`（多音轨仅第一轨提示）；视频按 `VideoArgs`；缩放 None 仅偶数对齐；LongEdge 只缩不放；Fit 保持比例补边不拉；Scale 整数倍缩小；FrameRate 只降不升；音频 `copy` 或指定编码（无音轨 `-an`）；默认不继承章节（`-map_chapters -1`）。MP4 文本字幕转 `mov_text`，图形字幕在 Validate 提前以改 MKV/关保留拦截；`ValidateAudioCopy` 在 mp4+copy 时仅接受 aac/mp3/ac3/eac3/alac/opus/flac（不兼容提示重编或 MKV）。HDR 源只保留原色彩标记并提示不转 SDR（不是色调映射）。
- 输出先渲染到同目录隐藏 `.<taskId>` 临时文件（或指定 TempDirectory），`VideoCompressEngine` 校验（时长、输出有视频、copy 音频不能丢音轨、头尾 `CheckIntegrityAsync`）后 `FileMover.MoveAsync` 到唯一最终名；源字节/输出字节/时长/实际编码器/硬解硬编标记和体积变化写结果与诊断。取消/失败只删临时渲染文件。默认开启校验，关闭时结果明确提示未核实。

## 10. 配置

`%USERPROFILE%\.subfusion.json`，UTF-8 无 BOM、indent=2、不转义中文；只兼容 `.subfusion.json`，不迁移旧 `.subtitle_merger.json`。Core `AppConfig` 读写原始键值并保留未知键；App `AppSettings` 是强类型门面，赋值自动延迟 250ms 合并落盘，手动 Save 有锁与 dirty 标记。改键需同步 `AppSettings` 属性、`Read`、`Save`、`ResetToDefaults`；设置页只放全局项（主题/工具路径/重置/配置文件），功能参数放各自功能页。

- 外观/工具/会话：`theme`、`ffmpeg`、`ffprobe`、`last_dir`。
- 字幕：`container mode vcodec acodec crf preset workers suffix outdir sync_outdir keep_existing_subs keep_metadata convert_encoding hard_multi verify replace_source overwrite threshold match_engine_v2 match_strictness recursive`。默认：v2 开、标准、`overwrite=true`、`replace_source=false`、`workers=1`、`recursive=true`、探测并发固定 4。
- 单次合并：`merge_container merge_allow_reencode merge_codec merge_crf merge_preset merge_fit merge_audio merge_chapters merge_verify merge_delete_source merge_partial_reencode merge_auto_fallback merge_salvage merge_outdir merge_follow_source_dir`。
- 批量合并：`batch_container batch_codec batch_crf batch_preset batch_allow_reencode batch_verify batch_delete_source`。
- 裁剪：`trim_container trim_mode trim_rotation trim_codec trim_crf trim_preset trim_verify trim_outdir`（持久化模式 Copy/Precise，角度字符串 `"0" "90" "180" "270"`，编码器默认 `libx264`，CRF20，preset medium）。
- 压制：`compress_container compress_codec compress_encoder compress_backend compress_hw_quality compress_quality compress_rate_control compress_bitrate compress_preset compress_resize compress_long_edge compress_fps compress_reencode_audio compress_audio_bitrate compress_hw_decode compress_verify compress_outdir`（后端空/Amf/Nvenc/Qsv；画质默认23、码率2500、long_edge1080、fps0、音频重编192、硬解true、校验true）。
- `ResetToDefaults` 重置功能参数含不可逆开关（单次合并删源 false、批量删源 true、替换源 false等），刻意保留主题与工具路径。枚举值读取时白名单校验，非法值回落默认。

## 11. 修改时的高风险约束

- 进程：取消/超时必须杀进程树并等管道收尾；读取结果判失败前先 `ThrowIfCancellationRequested()`，被取消的退出码不当作素材损坏或工具缺失。异步校验用 `WaitAsync(token)` 只取消等待。进度回调抛异常不得让已完整复制输出被删（`FileMover`/`GroupFolderExporter`/`FfmpegRunner`）。
- 文件安全：仅写任务临时路径，校验通过才原子式落盘/避让改名；删源与删半成品只动自己创建的路径。成功与取消竞态先判成功；跨卷复制成功但删源失败须抛异常。超长文件名唯一化不能切坏 UTF-16 代理对，撞名耗尽用 GUID。
- 合并/章节：兼容判断、Remux/Reencode 分类、少数派基准与章节时间轴均只有一个实现点；`ConcatList` 统一处理反斜杠、单引号、`file:` 前缀及无 BOM；修复不要退回整片全量解码删源。
- 字幕：v2 改动只进 `Matching` 并补 W 语料；自动精确率优先，边际不够降为建议。`OutputPlan.ExpectedSubs` 冻结；未探测成功不得建字幕属性命令；转换失败不得算成功。`ReplaceSource` 的 `needMove`（改到最终名）与删源独立；`Verify` 语义见第 5 节，勿改成无条件删/无条件不删。
- 裁剪：Precise 必须音视频同重编；Copy 只元数据旋转、Precise 只 transpose，不同时两法；`SnapToKeyframe` 与 UI 标尺一致（无容差向前取），时间范围共用 `NormalizeRange`。
- 压制：新编码器或参数改动用真实 ffmpeg `-f null -` 核验；stderr 出现 `Unable to parse` 或 `has not been used for any stream` 即参数被拒/被忽略。三后端与软硬件参数只能走 `VideoEncoder`。
- GUI/XAML：新增页面同步 `ShellViewModel.PageTitles`、`MainWindow.NavigateTo`、`NavigationView`、VM/页面；模板 `{StaticResource}` 和转换器必须已在 `App.xaml`/资源字典登记（C 组资源扫描 + `--subs-dialog-e2e`）。异步处理器用 `CrashGuard.FireAndForget`。列表拖动需 `DragOver` 接受 `DataPackageOperation.Move` 并把实际顺序回写集合（`ListReorder.ComputeMoves`）。
- 测试：外部媒体由 lavfi 现场生成并显式用 `setparams` 写 BT.709；带尺寸门槛的断言须确认真的执行，避免静默全绿。不要为通过测试改冻结 reference。编码/发布/图标/依赖变更后重跑 `--no-incremental` 构建、完整自检与单文件发布验证。
