import Foundation

// MARK: - 回环 REST API（路由表在 RESTRouter）

extension DownloadStore {
    /// 每次请求新建：路由本身无状态，也不该让 Store 长期持有协议层对象。
    var restRouter: RESTRouter { RESTRouter(store: self) }

    /// 同步 REST 入口。路由与响应格式见 `RESTRouter`。
    public func handleRESTAPI(method: String, path: String, body: Data) -> Data {
        restRouter.handle(method: method, path: path, body: body)
    }

    /// Async REST surface. Torrent snapshots and yt-dlp resolution cannot run
    /// inside the synchronous `handleRESTAPI` hop without blocking the main
    /// actor, so `NativeMessagingServer` routes these paths here instead.
    /// Returns nil for any path it does not own (server answers 404).
    public func handleAsyncREST(method: String, path: String, body: Data) async -> Data? {
        await restRouter.handleAsync(method: method, path: path, body: body)
    }
}
