import Foundation
import CryptoKit
import os
import OSLog


/// 低速熔断阈值（aria2 `lowest-speed-limit` 的最小版）。
/// 0 = 关闭；持续低于阈值超过 `sustainedSeconds` 才判断开，避免瞬时抖动误杀。
enum LowSpeedPolicy {
    static let key = "Siphon.lowSpeedLimit"
    static let sustainedSeconds: TimeInterval = 10

    static var limit: Int64 {
        get { max(0, Int64(UserDefaults.standard.integer(forKey: key))) }
        set { UserDefaults.standard.set(Int(max(0, newValue)), forKey: key) }
    }
}
