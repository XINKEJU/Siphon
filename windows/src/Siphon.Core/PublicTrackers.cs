namespace Siphon.Core;

/// <summary>
/// H9：公共 tracker 注入（MDM public_trackers 口径）。BT / 磁力任务启动时把
/// 公共 tracker 列表经 aria2 的 <c>bt-tracker</c> 选项注入（覆盖 torrent 与 magnet，
/// 包括刚由元数据解析出的任务）。默认启用；用户补充列表一行一个、逗号均可。
/// 列表为 ngosang/trackerslist「best」快照（功能数据，非代码），可随时被
/// PublicTrackersCustom 追加覆盖。
/// </summary>
public static class PublicTrackers
{
    private static readonly object Gate = new();
    private static bool _enabled = true;
    private static string _custom = "";

    /// <summary>把配置快照进内存；DownloadManager 启动与设置变更时调用。</summary>
    public static void Apply(SiphonConfig config)
    {
        lock (Gate)
        {
            _enabled = config.PublicTrackersEnabled;
            _custom = config.PublicTrackersCustom ?? "";
        }
    }

    /// <summary>aria2 <c>bt-tracker</c> 的值（逗号分隔）；空 = 不注入。</summary>
    public static string BtTrackerValue()
    {
        lock (Gate)
        {
            if (!_enabled)
            {
                return "";
            }

            // G13：优先用 bootstrap 缓存清单；无缓存或离线时回落到内置快照。
            var bootstrap = BootstrapLists.Get(BootstrapLists.PublicTrackersName);
            var sources = !string.IsNullOrWhiteSpace(bootstrap)
                ? SplitList(bootstrap).Concat(DefaultTrackers)
                : DefaultTrackers.AsEnumerable();

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<string>();
            foreach (var tracker in sources.Concat(SplitList(_custom)))
            {
                if (seen.Add(tracker))
                {
                    list.Add(tracker);
                }
            }

            return string.Join(",", list);
        }
    }

    private static IEnumerable<string> SplitList(string text) =>
        (text ?? "").Split([',', '\r', '\n', ';'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>默认公共 tracker（ngosang/trackerslist best 快照）。</summary>
    public static readonly string[] DefaultTrackers =
    [
        "udp://tracker.opentrackr.org:1337/announce",
        "udp://open.demonii.com:1337/announce",
        "udp://open.stealth.si:80/announce",
        "udp://tracker.torrent.eu.org:451/announce",
        "udp://exodus.desync.com:6969/announce",
        "udp://tracker.tiny-vps.com:6969/announce",
        "udp://tracker.dler.org:6969/announce",
        "udp://opentracker.io:6969/announce",
        "udp://tracker.internetwarriors.net:1337/announce",
        "udp://9.rarbg.com:2810/announce",
        "http://tracker.opentrackr.org:1337/announce",
        "http://open.acgnxtracker.com:80/announce"
    ];
}
