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
    /// <summary>白名单为空（不限制）时握手返回的等价全集。</summary>
    public static readonly string[] Default =
    {
        // 压缩包
        "ZIP", "RAR", "7Z", "TAR", "GZ", "BZ2", "XZ", "TGZ", "TBZ2", "LZ", "LZMA",
        // 文档与电子书
        "PDF", "DOC", "DOCX", "XLS", "XLSX", "PPT", "PPTX", "ODT", "ODS", "ODP", "RTF",
        "EPUB", "MOBI", "AZW", "AZW3", "DJVU",
        // 安装包与镜像
        "EXE", "MSI", "DMG", "PKG", "DEB", "RPM", "APK", "IPA", "APPIMAGE",
        "ISO", "IMG", "VMDK", "VDI", "VHD",
        // 音视频
        "MP3", "M4A", "AAC", "FLAC", "OGG", "WAV", "WMA", "OPUS", "AIFF", "APE",
        "MP4", "M4V", "MKV", "WEBM", "AVI", "MOV", "FLV", "WMV",
        "MPG", "MPEG", "3GP", "3G2", "TS", "M2TS", "VOB", "OGV",
        // 其他
        "TORRENT", "GGUF", "SAFETENSORS", "ONNX", "GLB", "STL", "OBJ", "FBX"
    };
}
