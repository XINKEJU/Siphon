import Foundation
import AVFoundation

/// 把分别下载的视频轨与音频轨合并成一个可播放文件。
///
/// HLS/DASH 的常见布局会把视频与音频拆到两个 AdaptationSet / rendition 中，
/// 只下载带宽最高的一路会得到“无声视频”。这里用 AVFoundation 的 passthrough
/// 导出把两轨合成一个容器，不重编码，也不依赖 ffmpeg。
///
/// 合并失败时返回 false，调用方保留已下载的视频轨，避免整包下载失败。
public enum MediaMuxer {
    public static func mux(video: URL, audio: URL, output: URL,
                           fileType: AVFileType = .mp4) async -> Bool {
        let videoAsset = AVURLAsset(url: video)
        let audioAsset = AVURLAsset(url: audio)
        guard let videoTracks = try? await videoAsset.loadTracks(withMediaType: .video),
              let audioTracks = try? await audioAsset.loadTracks(withMediaType: .audio),
              let videoTrack = videoTracks.first,
              let audioTrack = audioTracks.first,
              // 用轨道自身的 timeRange，避免 TS 的 PTS 起点不为 0 时插入空区间。
              let videoRange = try? await videoTrack.load(.timeRange),
              let audioRange = try? await audioTrack.load(.timeRange),
              videoRange.duration.seconds.isFinite, videoRange.duration.seconds > 0,
              audioRange.duration.seconds.isFinite, audioRange.duration.seconds > 0 else {
            return false
        }

        let composition = AVMutableComposition()
        guard let composedVideo = composition.addMutableTrack(
                withMediaType: .video, preferredTrackID: kCMPersistentTrackID_Invalid),
              let composedAudio = composition.addMutableTrack(
                withMediaType: .audio, preferredTrackID: kCMPersistentTrackID_Invalid) else {
            return false
        }
        do {
            try composedVideo.insertTimeRange(videoRange, of: videoTrack, at: .zero)
            // 音轨可能比视频略长/略短；只取重叠部分，避免导出失败。
            let overlap = min(videoRange.duration, audioRange.duration)
            try composedAudio.insertTimeRange(
                CMTimeRange(start: audioRange.start, duration: overlap),
                of: audioTrack, at: .zero)
        } catch {
            return false
        }

        guard let session = AVAssetExportSession(asset: composition,
                                                 presetName: AVAssetExportPresetPassthrough),
              session.supportedFileTypes.contains(fileType) else { return false }
        do {
            try await session.export(to: output, as: fileType)
        } catch {
            try? FileManager.default.removeItem(at: output)
            return false
        }

        let attrs = try? FileManager.default.attributesOfItem(atPath: output.path)
        let size = (attrs?[.size] as? NSNumber)?.int64Value ?? 0
        if size <= 0 {
            try? FileManager.default.removeItem(at: output)
            return false
        }
        return true
    }
}