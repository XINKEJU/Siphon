namespace Siphon.Core;

/// <summary>
/// D6/D7：浏览器接管的默认扩展名白名单。
///
/// 与 macOS <c>BrowserCaptureRules.defaultTypes</c> 以及设置页「文件类型」的目录保持一致，
/// 三者必须同步，否则 <c>/rules</c> 握手返回的白名单会与应用内看到的选项不符。
///
/// 线上格式是「空格分隔的大写扩展名」，扩展用
/// <c>String(r.types).toLowerCase().split(/\s+/)</c> 解析，所以顺序与大小写都无所谓，
/// 但绝不能发成数组或协议名。
/// </summary>
public static class BrowserCaptureTypes
{
    /// <summary>
    /// 设置页「文件类型」的分组目录（P1 重构自 OptionsWindow.Net 的 CaptureCatalog）。
    /// 白名单全集 <see cref="Default"/> 由这份分组平铺生成——单一事实来源，
    /// 界面看到的分组与扩展实际拿到的白名单天然一致。
    /// </summary>
    public static readonly (string Title, string[] Types)[] Groups =
    {
        (L10n.T("压缩包"), new[] { "ZIP", "RAR", "7Z", "TAR", "GZ", "BZ2", "XZ", "TGZ", "TBZ2", "LZ", "LZMA" }),
        (L10n.T("文档与电子书"), new[]
        {
            "PDF", "DOC", "DOCX", "XLS", "XLSX", "PPT", "PPTX", "ODT", "ODS", "ODP", "RTF",
            "EPUB", "MOBI", "AZW", "AZW3", "DJVU"
        }),
        (L10n.T("安装包与镜像"), new[]
        {
            "EXE", "MSI", "DMG", "PKG", "DEB", "RPM", "APK", "IPA", "APPIMAGE",
            "ISO", "IMG", "VMDK", "VDI", "VHD"
        }),
        (L10n.T("音视频"), new[]
        {
            "MP3", "M4A", "AAC", "FLAC", "OGG", "WAV", "WMA", "OPUS", "AIFF", "APE",
            "MP4", "M4V", "MKV", "WEBM", "AVI", "MOV", "FLV", "WMV",
            "MPG", "MPEG", "3GP", "3G2", "TS", "M2TS", "VOB", "OGV"
        }),
        (L10n.T("其他"), new[] { "TORRENT", "GGUF", "SAFETENSORS", "ONNX", "GLB", "STL", "OBJ", "FBX" })
    };

    /// <summary>白名单为空（不限制）时握手返回的等价全集。由 <see cref="Groups"/> 平铺生成。</summary>
    public static readonly string[] Default =
        Groups.SelectMany(group => group.Types).ToArray();

    /// <summary>归一化用户输入的扩展名：去空白、去前导点（中英文），转大写。</summary>
    public static string Normalize(string value)
        => (value ?? "").Trim().TrimStart('.', '。').ToUpperInvariant();
}
