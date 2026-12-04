using System.Globalization;
using SubFusion.Core;
using SubFusion.Core.Services;

namespace SubFusion.App.Services;

/// <summary>
/// 用户偏好的强类型门面：包住 Core 的 <see cref="AppConfig"/>（JSON 键值存储），
/// 提供带默认值的属性与统一的 <see cref="Save"/>。
///
/// 所有属性赋值都经 <see cref="SetValue{T}"/> 自动落盘；Save 在一把锁内完成，
/// 并用 _dirty 保证同一批修改只写一次文件，避免并发写互相覆盖或重复写盘。
/// Read 用 _suppressSave 抑制自动保存，避免在加载阶段把默认值写回配置。
/// </summary>
public sealed class AppSettings
{
    private readonly AppConfig _config;
    private readonly object _saveGate = new();
    private bool _suppressSave;
    private bool _dirty;
    /// <summary>已排入一次延迟写盘（用于合并连续修改）。</summary>
    private bool _savePending;

    private AppSettings(AppConfig config) => _config = config;

    public static AppSettings Load() => new(AppConfig.Load());

    public string ConfigPath => AppConfig.ConfigPath;

    private void SetValue<T>(ref T field, T value)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        _dirty = true;
        if (!_suppressSave) ScheduleSave();
    }

    /// <summary>
    /// 合并写盘：拖动 NumberBox 时每个增量都会触发一次属性赋值，
    /// 逐次同步写文件（WriteAllText + Move，且跑在 UI 线程）会让界面明显发滞，
    /// 还会连带触发下游的重新分析。这里把 250 ms 内的连续修改合并成一次落盘。
    /// </summary>
    private void ScheduleSave()
    {
        lock (_saveGate)
        {
            if (_savePending) return;
            _savePending = true;
        }

        _ = Task.Delay(250).ContinueWith(_ =>
        {
            lock (_saveGate) _savePending = false;
            Save();
        }, TaskScheduler.Default);
    }

    #region 外观

    private string _theme = "system";
    public string Theme { get => _theme; set => SetValue(ref _theme, value); }

    #endregion

    #region 外部工具

    private string _ffmpegPath = "";
    public string FfmpegPath { get => _ffmpegPath; set => SetValue(ref _ffmpegPath, value); }
    private string _ffprobePath = "";
    public string FfprobePath { get => _ffprobePath; set => SetValue(ref _ffprobePath, value); }

    #endregion

    #region 字幕合并默认值

    private string _container = "mkv";
    public string Container { get => _container; set => SetValue(ref _container, value); }
    private string _mode = "soft";
    public string Mode { get => _mode; set => SetValue(ref _mode, value); }
    private string _vcodec = "copy";
    public string Vcodec { get => _vcodec; set => SetValue(ref _vcodec, value); }
    private string _acodec = "copy";
    public string Acodec { get => _acodec; set => SetValue(ref _acodec, value); }
    private double _crf = 20;
    public double Crf { get => _crf; set => SetValue(ref _crf, value); }
    private string _preset = "medium";
    public string Preset { get => _preset; set => SetValue(ref _preset, value); }
    private double _workers = 1;
    public double Workers { get => _workers; set => SetValue(ref _workers, value); }
    private string _suffix = "";
    public string Suffix { get => _suffix; set => SetValue(ref _suffix, value); }
    private string _outputDir = "";
    public string OutputDir { get => _outputDir; set => SetValue(ref _outputDir, value); }
    private bool _syncOutputDir = true;
    public bool SyncOutputDir { get => _syncOutputDir; set => SetValue(ref _syncOutputDir, value); }
    private bool _keepExistingSubs = true;
    public bool KeepExistingSubs { get => _keepExistingSubs; set => SetValue(ref _keepExistingSubs, value); }
    private bool _keepMetadata = true;
    public bool KeepMetadata { get => _keepMetadata; set => SetValue(ref _keepMetadata, value); }
    private bool _convertEncoding = true;
    public bool ConvertEncoding { get => _convertEncoding; set => SetValue(ref _convertEncoding, value); }
    private bool _hardMulti = true;
    public bool HardMulti { get => _hardMulti; set => SetValue(ref _hardMulti, value); }
    private bool _verify = true;
    public bool Verify { get => _verify; set => SetValue(ref _verify, value); }
    private bool _replaceSource;
    public bool ReplaceSource { get => _replaceSource; set => SetValue(ref _replaceSource, value); }
    private bool _overwrite = true;
    public bool Overwrite { get => _overwrite; set => SetValue(ref _overwrite, value); }
    private double _threshold = Constants.DefaultThreshold;
    public double Threshold { get => _threshold; set => SetValue(ref _threshold, value); }

    /// <summary>
    /// 是否使用 v2 匹配引擎（结构化解析 + 证据打分 + 间隔分档）。
    /// 保留开关而不是直接替换：旧引擎的行为已经过大量真实目录验证，出问题要能一键回退。
    /// </summary>
    private bool _matchEngineV2 = true;
    public bool MatchEngineV2 { get => _matchEngineV2; set => SetValue(ref _matchEngineV2, value); }

    /// <summary>匹配严格度：严格 / 标准 / 宽松。取代原来的裸浮点阈值。</summary>
    private string _matchStrictness = "标准";
    public string MatchStrictness { get => _matchStrictness; set => SetValue(ref _matchStrictness, value); }
    private bool _recursive = true;
    public bool Recursive { get => _recursive; set => SetValue(ref _recursive, value); }

    #endregion

    #region 视频合并默认值

    private string _mergeContainer = "mkv";
    public string MergeContainer { get => _mergeContainer; set => SetValue(ref _mergeContainer, value); }
    private bool _mergeAllowReencode = true;
    public bool MergeAllowReencode { get => _mergeAllowReencode; set => SetValue(ref _mergeAllowReencode, value); }
    // 默认关闭：删除源文件不可逆，必须是用户显式选择加入的行为。
    private bool _mergeDeleteSource;
    public bool MergeDeleteSource { get => _mergeDeleteSource; set => SetValue(ref _mergeDeleteSource, value); }
    // 默认开启：只重编码偏离多数派的片段，其余保留原样；核对不过会自动退回全量重编码。
    private bool _mergePartialReencode = true;
    public bool MergePartialReencode { get => _mergePartialReencode; set => SetValue(ref _mergePartialReencode, value); }
    // 默认关闭：参数一致时 concat 极少失败，真失败更可能是文件本身有问题。
    private bool _mergeAutoFallback;
    public bool MergeAutoFallback { get => _mergeAutoFallback; set => SetValue(ref _mergeAutoFallback, value); }
    private string _mergeCodec = "";
    public string MergeCodec { get => _mergeCodec; set => SetValue(ref _mergeCodec, value); }
    private double _mergeCrf = 20;
    public double MergeCrf { get => _mergeCrf; set => SetValue(ref _mergeCrf, value); }
    private string _mergePreset = "medium";
    public string MergePreset { get => _mergePreset; set => SetValue(ref _mergePreset, value); }
    /// <summary>Contain / Cover / Stretch（与 Core 的 FitMode 名称一致）。</summary>
    private string _mergeFit = "Contain";
    public string MergeFit { get => _mergeFit; set => SetValue(ref _mergeFit, value); }
    /// <summary>Auto / Reencode / Copy（与 Core 的 AudioStrategy 名称一致）。</summary>
    private string _mergeAudio = "Auto";
    public string MergeAudio { get => _mergeAudio; set => SetValue(ref _mergeAudio, value); }
    private bool _mergeChapters = true;
    public bool MergeChapters { get => _mergeChapters; set => SetValue(ref _mergeChapters, value); }
    private bool _mergeVerify = true;
    public bool MergeVerify { get => _mergeVerify; set => SetValue(ref _mergeVerify, value); }
    private string _mergeOutputDir = "";
    public string MergeOutputDir { get => _mergeOutputDir; set => SetValue(ref _mergeOutputDir, value); }
    // 默认开启：成品与源视频放在同一目录，是绝大多数人的实际习惯。
    // 关闭后才使用上面的固定输出目录。
    private bool _mergeFollowSourceDir = true;
    public bool MergeFollowSourceDir { get => _mergeFollowSourceDir; set => SetValue(ref _mergeFollowSourceDir, value); }
    // 默认开启：截断的素材（下载中断/录制崩溃）保留可读部分，而不是让整批合并失败。
    private bool _mergeSalvage = true;
    public bool MergeSalvage { get => _mergeSalvage; set => SetValue(ref _mergeSalvage, value); }

    #endregion

    #region 批量合并默认值

    private string _batchContainer = "mkv";
    public string BatchContainer { get => _batchContainer; set => SetValue(ref _batchContainer, value); }
    private string _batchCodec = "";
    public string BatchCodec { get => _batchCodec; set => SetValue(ref _batchCodec, value); }
    private double _batchCrf = 20;
    public double BatchCrf { get => _batchCrf; set => SetValue(ref _batchCrf, value); }
    private string _batchPreset = "medium";
    public string BatchPreset { get => _batchPreset; set => SetValue(ref _batchPreset, value); }
    private bool _batchAllowReencode = true;
    public bool BatchAllowReencode { get => _batchAllowReencode; set => SetValue(ref _batchAllowReencode, value); }
    private bool _batchVerify = true;
    public bool BatchVerify { get => _batchVerify; set => SetValue(ref _batchVerify, value); }
    // 批量合并的用途是「整理归档」，用户明确选择了合并后删除源文件的默认行为。
    private bool _batchDeleteSource = true;
    public bool BatchDeleteSource { get => _batchDeleteSource; set => SetValue(ref _batchDeleteSource, value); }

    #endregion

    #region 视频裁剪默认值

    private string _trimContainer = "mkv";
    public string TrimContainer { get => _trimContainer; set => SetValue(ref _trimContainer, value); }
    /// <summary>"Copy"（无损，默认）或 "Precise"（重编码所选区间）。</summary>
    private string _trimMode = "Copy";
    public string TrimMode { get => _trimMode; set => SetValue(ref _trimMode, value); }
    /// <summary>旋转角度："0" / "90" / "180" / "270"（顺时针）。</summary>
    private string _trimRotation = "0";
    public string TrimRotation { get => _trimRotation; set => SetValue(ref _trimRotation, value); }
    private string _trimCodec = "libx264";
    public string TrimCodec { get => _trimCodec; set => SetValue(ref _trimCodec, value); }
    private double _trimCrf = 20;
    public double TrimCrf { get => _trimCrf; set => SetValue(ref _trimCrf, value); }
    private string _trimPreset = "medium";
    public string TrimPreset { get => _trimPreset; set => SetValue(ref _trimPreset, value); }
    private bool _trimVerify = true;
    public bool TrimVerify { get => _trimVerify; set => SetValue(ref _trimVerify, value); }
    private string _trimOutputDir = "";
    public string TrimOutputDir { get => _trimOutputDir; set => SetValue(ref _trimOutputDir, value); }

    #endregion

    #region 视频压制默认值

    private string _compressContainer = "mp4";
    public string CompressContainer { get => _compressContainer; set => SetValue(ref _compressContainer, value); }
    /// <summary>"H264"（默认）或 "Hevc"。</summary>
    private string _compressCodec = "H264";
    public string CompressCodec { get => _compressCodec; set => SetValue(ref _compressCodec, value); }
    /// <summary>"auto"（有显卡就用显卡，默认）/ "hardware" / "software"。</summary>
    private string _compressEncoder = "auto";
    public string CompressEncoder { get => _compressEncoder; set => SetValue(ref _compressEncoder, value); }
    /// <summary>限定的硬件后端："" 表示不限，"Amf" / "Nvenc" / "Qsv"。</summary>
    private string _compressBackend = "";
    public string CompressBackend { get => _compressBackend; set => SetValue(ref _compressBackend, value); }
    /// <summary>硬件编码质量档："balanced"（默认）/ "speed" / "quality"。</summary>
    private string _compressHardwareQuality = "balanced";
    public string CompressHardwareQuality { get => _compressHardwareQuality; set => SetValue(ref _compressHardwareQuality, value); }
    /// <summary>画质档（CRF 语义，越小越清晰）。</summary>
    private double _compressQuality = 23;
    public double CompressQuality { get => _compressQuality; set => SetValue(ref _compressQuality, value); }
    private string _compressRateControl = "Quality";
    public string CompressRateControl { get => _compressRateControl; set => SetValue(ref _compressRateControl, value); }
    private double _compressBitrateKbps = 2500;
    public double CompressBitrateKbps { get => _compressBitrateKbps; set => SetValue(ref _compressBitrateKbps, value); }
    private string _compressPreset = "medium";
    public string CompressPreset { get => _compressPreset; set => SetValue(ref _compressPreset, value); }
    /// <summary>分辨率处理："None" / "LongEdge" / "Fit" / "Scale"。</summary>
    private string _compressResize = "None";
    public string CompressResize { get => _compressResize; set => SetValue(ref _compressResize, value); }
    /// <summary>"原样" / "1080" / "720" / "480" / "2160"。</summary>
    private string _compressLongEdge = "1080";
    public string CompressLongEdge { get => _compressLongEdge; set => SetValue(ref _compressLongEdge, value); }
    private double _compressFrameRate;
    public double CompressFrameRate { get => _compressFrameRate; set => SetValue(ref _compressFrameRate, value); }
    private bool _compressReencodeAudio = true;
    public bool CompressReencodeAudio { get => _compressReencodeAudio; set => SetValue(ref _compressReencodeAudio, value); }
    private double _compressAudioBitrate = 192;
    public double CompressAudioBitrate { get => _compressAudioBitrate; set => SetValue(ref _compressAudioBitrate, value); }
    private bool _compressHardwareDecode = true;
    public bool CompressHardwareDecode { get => _compressHardwareDecode; set => SetValue(ref _compressHardwareDecode, value); }
    private bool _compressVerify = true;
    public bool CompressVerify { get => _compressVerify; set => SetValue(ref _compressVerify, value); }
    private string _compressOutputDir = "";
    public string CompressOutputDir { get => _compressOutputDir; set => SetValue(ref _compressOutputDir, value); }

    #endregion

    #region 会话态

    /// <summary>上一次使用的目录，仅用于文件对话框的默认位置提示；赋值即持久化。</summary>
    private string _lastDir = "";
    public string LastDir { get => _lastDir; set => SetValue(ref _lastDir, value); }

    #endregion

    /// <summary>
    /// 把所有<功能参数>恢复为出厂默认值。主题与媒体工具路径刻意保留——
    /// 用户换过 ffmpeg 路径后重置参数，不应该连带把工具位置也清掉。
    ///
    /// 这份清单是「全部可重置字段」的唯一出处：字段增删时只改这里，
    /// 调用方（设置页的「恢复出厂默认值」）不需要知道有哪些参数。
    /// </summary>
    public void ResetToDefaults()
    {
        // 字幕合并
        Container = "mkv";
        Mode = "soft";
        Vcodec = "copy";
        Acodec = "copy";
        Crf = 20;
        Preset = "medium";
        Workers = 1;
        Suffix = "";
        OutputDir = "";
        SyncOutputDir = true;
        KeepExistingSubs = true;
        KeepMetadata = true;
        ConvertEncoding = true;
        HardMulti = true;
        Verify = true;
        ReplaceSource = false;
        Overwrite = true;
        Threshold = Constants.DefaultThreshold;
        MatchEngineV2 = true;
        MatchStrictness = "标准";
        Recursive = true;

        // 视频合并
        MergeContainer = "mkv";
        MergeAllowReencode = true;
        MergeCodec = "";
        MergeCrf = 20;
        MergePreset = "medium";
        MergeFit = "Contain";
        MergeAudio = "Auto";
        MergeChapters = true;
        MergeVerify = true;
        MergeOutputDir = "";
        MergeFollowSourceDir = true;
        // 这四个是不可逆/破坏性开关，漏掉它们会让「恢复出厂」名不副实：
        // 用户勾过「校验通过后删除源文件」之后重置，源文件仍会被删。
        MergeDeleteSource = false;
        MergePartialReencode = true;
        MergeAutoFallback = false;
        MergeSalvage = true;

        // 批量合并
        BatchContainer = "mkv";
        BatchCodec = "";
        BatchCrf = 20;
        BatchPreset = "medium";
        BatchAllowReencode = true;
        BatchVerify = true;
        BatchDeleteSource = true;

        // 视频裁剪
        TrimContainer = "mkv";
        TrimMode = "Copy";
        TrimRotation = "0";
        TrimCodec = "libx264";
        TrimCrf = 20;
        TrimPreset = "medium";
        TrimVerify = true;
        TrimOutputDir = "";

        // 视频压制
        CompressContainer = "mp4";
        CompressCodec = "H264";
        CompressEncoder = "auto";
        CompressBackend = "";
        CompressHardwareQuality = "balanced";
        CompressQuality = 23;
        CompressRateControl = "Quality";
        CompressBitrateKbps = 2500;
        CompressPreset = "medium";
        CompressResize = "None";
        CompressLongEdge = "1080";
        CompressFrameRate = 0;
        CompressReencodeAudio = true;
        CompressAudioBitrate = 192;
        CompressHardwareDecode = true;
        CompressVerify = true;
        CompressOutputDir = "";
    }

    /// <summary>从配置文件读取到属性（加载期间不回写）。</summary>
    public void Read()
    {
        _suppressSave = true;
        try
        {
            Theme = OneOf(Read("theme"), "system", "system", "light", "dark");

            FfmpegPath = Read("ffmpeg") ?? "";
            FfprobePath = Read("ffprobe") ?? "";

            Container = OneOf(Read("container"), "mkv", "mkv", "mp4", "same");
            Mode = OneOf(Read("mode"), "soft", "soft", "hard");
            Vcodec = OneOf(Read("vcodec"), "copy", "copy", "libx264", "libx265", "h264_nvenc");
            Acodec = OneOf(Read("acodec"), "copy", "copy", "aac");
            Preset = OneOf(Read("preset"), "medium",
                "ultrafast", "veryfast", "fast", "medium", "slow", "veryslow");
            Crf = Number(Read("crf"), 20);
            Workers = Number(Read("workers"), 1);
            Suffix = Read("suffix") ?? "";
            OutputDir = Read("outdir") ?? "";
            SyncOutputDir = Bool("sync_outdir", true);
            KeepExistingSubs = Bool("keep_existing_subs", true);
            KeepMetadata = Bool("keep_metadata", true);
            ConvertEncoding = Bool("convert_encoding", true);
            HardMulti = Bool("hard_multi", true);
            Verify = Bool("verify", true);
            ReplaceSource = Bool("replace_source", false);
            Overwrite = Bool("overwrite", true);
            Threshold = Number(Read("threshold"), Constants.DefaultThreshold);
            MatchEngineV2 = Bool("match_engine_v2", true);
            MatchStrictness = OneOf(Read("match_strictness"), "标准", "严格", "标准", "宽松");
            Recursive = Bool("recursive", true);

            MergeContainer = OneOf(Read("merge_container"), "mkv", "mkv", "mp4");
            MergeAllowReencode = Bool("merge_allow_reencode", true);
            MergeCodec = OneOf(Read("merge_codec"), "", "", "libx264", "libx265");
            MergeCrf = Number(Read("merge_crf"), 20);
            MergePreset = OneOf(Read("merge_preset"), "medium",
                "ultrafast", "veryfast", "fast", "medium", "slow", "veryslow");
            MergeFit = OneOf(Read("merge_fit"), "Contain", "Contain", "Cover", "Stretch");
            MergeAudio = OneOf(Read("merge_audio"), "Auto", "Auto", "Reencode", "Copy");
            MergeChapters = Bool("merge_chapters", true);
            MergeVerify = Bool("merge_verify", true);
            MergeDeleteSource = Bool("merge_delete_source", false);
            MergePartialReencode = Bool("merge_partial_reencode", true);
            MergeAutoFallback = Bool("merge_auto_fallback", false);
            MergeSalvage = Bool("merge_salvage", true);
            MergeOutputDir = Read("merge_outdir") ?? "";
            MergeFollowSourceDir = Bool("merge_follow_source_dir", true);

            BatchContainer = OneOf(Read("batch_container"), "mkv", "mkv", "mp4");
            BatchCodec = OneOf(Read("batch_codec"), "", "", "libx264", "libx265");
            BatchCrf = Number(Read("batch_crf"), 20);
            BatchPreset = OneOf(Read("batch_preset"), "medium",
                "ultrafast", "veryfast", "fast", "medium", "slow", "veryslow");
            BatchAllowReencode = Bool("batch_allow_reencode", true);
            BatchVerify = Bool("batch_verify", true);
            BatchDeleteSource = Bool("batch_delete_source", true);

            TrimContainer = OneOf(Read("trim_container"), "mkv", "mkv", "mp4");
            TrimMode = OneOf(Read("trim_mode"), "Copy", "Copy", "Precise");
            TrimRotation = OneOf(Read("trim_rotation"), "0", "0", "90", "180", "270");
            TrimCodec = OneOf(Read("trim_codec"), "libx264", "libx264", "libx265");
            TrimCrf = Number(Read("trim_crf"), 20);
            TrimPreset = OneOf(Read("trim_preset"), "medium",
                "ultrafast", "veryfast", "fast", "medium", "slow", "veryslow");
            TrimVerify = Bool("trim_verify", true);
            TrimOutputDir = Read("trim_outdir") ?? "";

            CompressContainer = OneOf(Read("compress_container"), "mp4", "mp4", "mkv");
            CompressCodec = OneOf(Read("compress_codec"), "H264", "H264", "Hevc");
            CompressEncoder = OneOf(Read("compress_encoder"), "auto", "auto", "hardware", "software");
            CompressBackend = OneOf(Read("compress_backend"), "", "", "Amf", "Nvenc", "Qsv");
            CompressHardwareQuality = OneOf(Read("compress_hw_quality"), "balanced",
                "balanced", "speed", "quality");
            CompressQuality = Number(Read("compress_quality"), 23);
            CompressRateControl = OneOf(Read("compress_rate_control"), "Quality", "Quality", "Bitrate");
            CompressBitrateKbps = Number(Read("compress_bitrate"), 2500);
            CompressPreset = OneOf(Read("compress_preset"), "medium",
                "ultrafast", "veryfast", "fast", "medium", "slow", "veryslow");
            CompressResize = OneOf(Read("compress_resize"), "None", "None", "LongEdge", "Fit", "Scale");
            CompressLongEdge = OneOf(Read("compress_long_edge"), "1080",
                "2160", "1440", "1080", "720", "480", "360");
            CompressFrameRate = Number(Read("compress_fps"), 0);
            CompressReencodeAudio = Bool("compress_reencode_audio", true);
            CompressAudioBitrate = Number(Read("compress_audio_bitrate"), 192);
            CompressHardwareDecode = Bool("compress_hw_decode", true);
            CompressVerify = Bool("compress_verify", true);
            CompressOutputDir = Read("compress_outdir") ?? "";

            LastDir = Read("last_dir") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (LastDir.Length == 0)
                LastDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
        finally
        {
            _suppressSave = false;
            _dirty = false; // 刚从磁盘加载，没有未保存的修改
        }
    }

    /// <summary>把当前全部属性写入配置；同一锁内串行化，避免并发写丢更新。</summary>
    public void Save()
    {
        if (_suppressSave) return;
        lock (_saveGate)
        {
            if (!_dirty) return;
            try
            {
                _config.Set("theme", Theme);

                _config.Set("ffmpeg", FfmpegPath);
                _config.Set("ffprobe", FfprobePath);
                _config.Set("container", Container);
                _config.Set("mode", Mode);
                _config.Set("vcodec", Vcodec);
                _config.Set("acodec", Acodec);
                // 与原 Python 版一致：这几个数值以字符串写入
                _config.Set("crf", ((int)Crf).ToString(CultureInfo.InvariantCulture));
                _config.Set("preset", Preset);
                _config.Set("workers", ((int)Workers).ToString(CultureInfo.InvariantCulture));
                _config.Set("suffix", Suffix);
                _config.Set("outdir", OutputDir);
                _config.Set("sync_outdir", SyncOutputDir);
                _config.Set("keep_existing_subs", KeepExistingSubs);
                _config.Set("keep_metadata", KeepMetadata);
                _config.Set("convert_encoding", ConvertEncoding);
                _config.Set("hard_multi", HardMulti);
                _config.Set("verify", Verify);
                _config.Set("replace_source", ReplaceSource);
                _config.Set("overwrite", Overwrite);
                _config.Set("threshold", Threshold.ToString("0.##", CultureInfo.InvariantCulture));
                _config.Set("match_engine_v2", MatchEngineV2);
                _config.Set("match_strictness", MatchStrictness);
                _config.Set("recursive", Recursive);

                _config.Set("merge_container", MergeContainer);
                _config.Set("merge_allow_reencode", MergeAllowReencode);
                _config.Set("merge_codec", MergeCodec);
                _config.Set("merge_crf", ((int)MergeCrf).ToString(CultureInfo.InvariantCulture));
                _config.Set("merge_preset", MergePreset);
                _config.Set("merge_fit", MergeFit);
                _config.Set("merge_audio", MergeAudio);
                _config.Set("merge_chapters", MergeChapters);
                _config.Set("merge_verify", MergeVerify);
                _config.Set("merge_delete_source", MergeDeleteSource);
                _config.Set("merge_partial_reencode", MergePartialReencode);
                _config.Set("merge_auto_fallback", MergeAutoFallback);
                _config.Set("merge_salvage", MergeSalvage);
                _config.Set("merge_outdir", MergeOutputDir);
                _config.Set("merge_follow_source_dir", MergeFollowSourceDir);

                _config.Set("batch_container", BatchContainer);
                _config.Set("batch_codec", BatchCodec);
                _config.Set("batch_crf", ((int)BatchCrf).ToString(CultureInfo.InvariantCulture));
                _config.Set("batch_preset", BatchPreset);
                _config.Set("batch_allow_reencode", BatchAllowReencode);
                _config.Set("batch_verify", BatchVerify);
                _config.Set("batch_delete_source", BatchDeleteSource);

                _config.Set("trim_container", TrimContainer);
                _config.Set("trim_mode", TrimMode);
                _config.Set("trim_rotation", TrimRotation);
                _config.Set("trim_codec", TrimCodec);
                _config.Set("trim_crf", ((int)TrimCrf).ToString(CultureInfo.InvariantCulture));
                _config.Set("trim_preset", TrimPreset);
                _config.Set("trim_verify", TrimVerify);
                _config.Set("trim_outdir", TrimOutputDir);

                _config.Set("compress_container", CompressContainer);
                _config.Set("compress_codec", CompressCodec);
                _config.Set("compress_encoder", CompressEncoder);
                _config.Set("compress_backend", CompressBackend);
                _config.Set("compress_hw_quality", CompressHardwareQuality);
                _config.Set("compress_quality", ((int)CompressQuality).ToString(CultureInfo.InvariantCulture));
                _config.Set("compress_rate_control", CompressRateControl);
                _config.Set("compress_bitrate", ((int)CompressBitrateKbps).ToString(CultureInfo.InvariantCulture));
                _config.Set("compress_preset", CompressPreset);
                _config.Set("compress_resize", CompressResize);
                _config.Set("compress_long_edge", CompressLongEdge);
                _config.Set("compress_fps", ((int)CompressFrameRate).ToString(CultureInfo.InvariantCulture));
                _config.Set("compress_reencode_audio", CompressReencodeAudio);
                _config.Set("compress_audio_bitrate", ((int)CompressAudioBitrate).ToString(CultureInfo.InvariantCulture));
                _config.Set("compress_hw_decode", CompressHardwareDecode);
                _config.Set("compress_verify", CompressVerify);
                _config.Set("compress_outdir", CompressOutputDir);

                _config.Set("last_dir", LastDir);

                _config.Save();
                _dirty = false;
            }
            catch
            {
                _dirty = true; // 写盘失败，保留脏标记以便下次重试
                throw;
            }
        }
    }

    private string? Read(string key) => _config.Get(key);

    private bool Bool(string key, bool fallback)
        => _config.Has(key) && _config.GetBool(key) is bool value ? value : fallback;

    private static double Number(string? raw, double fallback)
        => double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            ? value : fallback;

    private static string OneOf(string? raw, string fallback, params string[] allowed)
        => raw is not null && allowed.Contains(raw, StringComparer.Ordinal) ? raw : fallback;
}
