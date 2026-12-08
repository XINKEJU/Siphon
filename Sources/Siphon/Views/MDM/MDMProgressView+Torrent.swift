import SwiftUI
import AppKit

extension MDMProgressView {
    // MARK: - Torrent five tabs

    @ViewBuilder
    func torrentFilesTab(_ task: DownloadTask) -> some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Text(MDMI18n.t("torrent.files")).font(.headline)
                Spacer()
                Text(MDMI18n.t("torrent.selectedCount",
                               "\(torrentSnapshot.files.filter(\.selected).count)",
                               "\(torrentSnapshot.files.count)"))
                    .font(.caption).foregroundStyle(.secondary)
            }
            if torrentSnapshot.files.isEmpty {
                Text(MDMI18n.t("torrent.metadataPending")).font(.caption).foregroundStyle(.secondary)
            } else {
                ForEach(torrentSnapshot.files) { file in
                    Button {
                        toggleFile(task, index: file.index)
                    } label: {
                        HStack {
                            Image(systemName: file.selected ? "checkmark.circle.fill" : "circle")
                                .foregroundStyle(file.selected ? .green : .secondary)
                            VStack(alignment: .leading) {
                                Text(file.displayName).font(.caption).lineLimit(1)
                                Text(file.path).font(.caption2).foregroundStyle(.secondary).lineLimit(1)
                            }
                            Spacer()
                            Text(Formatting.bytes(file.length)).font(.caption.monospacedDigit())
                            Text("\(Int(file.progress * 100))%").font(.caption.monospacedDigit())
                                .frame(width: 44, alignment: .trailing)
                        }
                    }
                    .buttonStyle(.plain)
                    .contentShape(Rectangle())
                }
            }
        }
        .padding(14)
    }

    @ViewBuilder
    func torrentPeersTab(_ task: DownloadTask) -> some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Text(MDMI18n.t("torrent.peers")).font(.headline)
                Spacer()
                Text(MDMI18n.t("torrent.connected", "\(torrentSnapshot.peers.count)"))
                    .font(.caption).foregroundStyle(.secondary)
            }
            if torrentSnapshot.peers.isEmpty {
                Text(MDMI18n.t("torrent.noPeers")).font(.caption).foregroundStyle(.secondary)
            } else {
                ForEach(torrentSnapshot.peers) { peer in
                    HStack {
                        Text(peer.address).font(.caption.monospaced())
                        Spacer()
                        Text("↓\(Formatting.speed(peer.downloadSpeed)) ↑\(Formatting.speed(peer.uploadSpeed))")
                            .font(.caption.monospacedDigit())
                        Text("\(Int(peer.progress * 100))%").font(.caption.monospacedDigit())
                            .frame(width: 44, alignment: .trailing)
                    }
                }
            }
        }
        .padding(14)
    }

    @ViewBuilder
    func torrentTrackersTab(_ task: DownloadTask) -> some View {
        VStack(alignment: .leading, spacing: 10) {
            Text(MDMI18n.t("torrent.trackers")).font(.headline)
            if torrentSnapshot.trackers.isEmpty {
                Text(MDMI18n.t("torrent.noTrackers")).font(.caption).foregroundStyle(.secondary)
            } else {
                ForEach(torrentSnapshot.trackers) { tracker in
                    HStack {
                        Image(systemName: tracker.status == "working" ? "checkmark.circle" : "circle")
                            .foregroundStyle(tracker.status == "working" ? .green : .secondary)
                        Text(tracker.url).font(.caption).lineLimit(1).truncationMode(.middle)
                        Spacer()
                        Text(tracker.status).font(.caption).foregroundStyle(.secondary)
                    }
                }
            }
        }
        .padding(14)
    }

    @ViewBuilder
    func torrentPiecesTab(_ task: DownloadTask) -> some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack {
                Text(MDMI18n.t("torrent.pieces")).font(.headline)
                Spacer()
                Text("\(torrentSnapshot.pieces.filter { $0.state == .complete }.count)/\(torrentSnapshot.numPieces)")
                    .font(.caption.monospacedDigit()).foregroundStyle(.secondary)
            }
            if torrentSnapshot.pieces.isEmpty {
                Text(MDMI18n.t("torrent.noPieces")).font(.caption).foregroundStyle(.secondary)
            } else {
                LazyVGrid(columns: Array(repeating: GridItem(.flexible(), spacing: 1), count: 32), spacing: 1) {
                    ForEach(torrentSnapshot.pieces) { piece in
                        Rectangle()
                            .fill(piece.state == .complete ? Color.green : Color.secondary.opacity(0.2))
                            .frame(height: 8)
                    }
                }
            }
        }
        .padding(14)
    }

    @ViewBuilder
    func torrentGeneralTab(_ task: DownloadTask) -> some View {
        VStack(alignment: .leading, spacing: 14) {
            GroupBox(MDMI18n.t("torrent.transfer")) {
                VStack(alignment: .leading, spacing: 8) {
                    statRow(MDMI18n.t("torrent.name"), torrentSnapshot.name.isEmpty ? task.name : torrentSnapshot.name)
                    statRow(MDMI18n.t("torrent.infoHash"), torrentSnapshot.infoHash ?? "—")
                    statRow(MDMI18n.t("torrent.size"), Formatting.bytes(torrentSnapshot.totalSize))
                    statRow(MDMI18n.t("torrent.downloaded"), Formatting.bytes(torrentSnapshot.downloaded))
                    statRow(MDMI18n.t("torrent.uploaded"), Formatting.bytes(torrentSnapshot.uploaded))
                    statRow(MDMI18n.t("torrent.shareRatio"), String(format: "%.2f", torrentSnapshot.shareRatio))
                    statRow(MDMI18n.t("torrent.downSpeed"), Formatting.speed(torrentSnapshot.downloadSpeed))
                    statRow(MDMI18n.t("torrent.upSpeed"), Formatting.speed(torrentSnapshot.uploadSpeed))
                    statRow(MDMI18n.t("torrent.seeders"), "\(torrentSnapshot.seeders) / \(torrentSnapshot.leechers)")
                }
            }

            GroupBox(MDMI18n.t("torrent.options")) {
                VStack(alignment: .leading, spacing: 10) {
                    Toggle(MDMI18n.t("torrent.sequential"), isOn: Binding(
                        get: { torrentSnapshot.isSequential },
                        set: { newValue in
                            Task { try? await store.setTorrentSequential(taskID, enabled: newValue) }
                        }
                    ))
                    HStack {
                        Button(MDMI18n.t("torrent.recheck")) {
                            Task { try? await store.recheckTorrent(taskID) }
                        }
                        Spacer()
                    }
                }
            }

            torrentSeedingGroupBox(task)
        }
        .padding(14)
    }

    /// Per-task seeding goals + upload cap. aria2 rejects `changeOption` once a
    /// download has finished, so a failure is reported instead of silently
    /// leaving the previous value in place.
    @ViewBuilder
    func torrentSeedingGroupBox(_ task: DownloadTask) -> some View {
        GroupBox(MDMI18n.t("torrent.seeding")) {
            VStack(alignment: .leading, spacing: 10) {
                statRow(MDMI18n.t("torrent.shareRatio"),
                        String(format: "%.2f", torrentSnapshot.shareRatio))
                statRow(MDMI18n.t("torrent.uploaded"),
                        Formatting.bytes(torrentSnapshot.uploaded))
                statRow(MDMI18n.t("torrent.upSpeed"),
                        Formatting.speed(torrentSnapshot.uploadSpeed))

                Divider()

                HStack {
                    Text(MDMI18n.t("torrent.seedRatioTarget"))
                    Spacer()
                    TextField("0", value: $seedRatioText, format: .number)
                        .textFieldStyle(.roundedBorder)
                        .frame(width: 90)
                }
                HStack {
                    Text(MDMI18n.t("torrent.seedTimeTarget"))
                    Spacer()
                    TextField("0", value: $seedTimeText, format: .number)
                        .textFieldStyle(.roundedBorder)
                        .frame(width: 90)
                }
                if store.torrentBackend?.supportsPerTaskUploadLimit ?? false {
                    HStack {
                        Text(MDMI18n.t("torrent.uploadLimit"))
                        Spacer()
                        TextField("0", value: $uploadLimitText, format: .number)
                            .textFieldStyle(.roundedBorder)
                            .frame(width: 90)
                    }
                }
                HStack {
                    Button(MDMI18n.t("torrent.applySeeding")) {
                        applySeeding(task)
                    }
                    Spacer()
                }
                if let seedingError {
                    Text(seedingError)
                        .font(.caption2).foregroundStyle(.red)
                }
                Text(MDMI18n.t("torrent.seedingHint"))
                    .font(.caption2).foregroundStyle(.tertiary)
            }
        }
    }

    private func applySeeding(_ task: DownloadTask) {
        let ratio = max(0, seedRatioText)
        let minutes = max(0, seedTimeText)
        let limit = max(0, uploadLimitText)
        seedingError = nil
        Task {
            do {
                try await store.setTorrentSeedRatio(taskID, ratio: ratio)
                try await store.setTorrentSeedTime(taskID, minutes: minutes)
                if store.torrentBackend?.supportsPerTaskUploadLimit ?? false {
                    try await store.setTorrentUploadLimit(taskID, bytesPerSec: limit)
                }
            } catch {
                seedingError = MDMI18n.t("torrent.seedingFailed",
                                        error.localizedDescription)
            }
        }
    }

    func statRow(_ label: String, _ value: String) -> some View {
        HStack {
            Text(label).font(.caption).foregroundStyle(.secondary)
            Spacer()
            Text(value).font(.caption.monospacedDigit()).lineLimit(1).truncationMode(.middle)
        }
    }

    /// Segment bitmap: one cell per 1/64 of the file, filled according to the
    /// engine's real segment cursors. MDM uses the same visualisation.
    func segmentGrid(_ task: DownloadTask) -> some View {
        let cells = 64
        let segments = store.segmentSnapshot(for: task.id)
        return LazyVGrid(columns: Array(repeating: GridItem(.flexible(), spacing: 2), count: 16),
                         spacing: 2) {
            ForEach(0..<cells, id: \.self) { index in
                let fraction = Self.cellFraction(index: index, cells: cells,
                                                 task: task, segments: segments)
                Rectangle()
                    .fill(fraction >= 1 ? Color(nsColor: .systemGreen)
                          : fraction > 0 ? Color(nsColor: .systemOrange)
                          : Color.secondary.opacity(0.18))
                    .frame(height: 10)
                    .cornerRadius(1)
            }
        }
    }

    private static func cellFraction(index: Int, cells: Int,
                                     task: DownloadTask,
                                     segments: [SegmentSnapshot]) -> Double {
        guard task.progress.totalBytes > 0 else { return 0 }
        let lo = Double(index) / Double(cells)
        let hi = Double(index + 1) / Double(cells)
        if segments.isEmpty {
            return Double(index) / Double(cells) < task.progress.percent ? 1 : 0
        }
        let total = Double(max(1, task.progress.totalBytes))
        var covered = 0.0
        for seg in segments where seg.knownEnd {
            let s = Double(seg.start) / total
            let e = Double(seg.end + 1) / total
            covered += max(0, min(hi, e) - max(lo, s)) * seg.fraction
        }
        return min(1, covered)
    }
}
