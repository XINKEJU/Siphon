import Foundation

// MARK: - MCP 工具面

extension DownloadStore {
    /// MCP server (Model Context Protocol) — lets AI clients manage downloads.
    /// Runs on a separate loopback port (17802) so it can be toggled independently
    /// of the browser-capture REST surface.
    public func setMCPEnabled(_ on: Bool) {
        mcpEnabled = on
        UserDefaults.standard.set(on, forKey: PreferenceKey.mcpEnabled)
        if on {
            let server = MCPServer()
            server.configure(handlers: mcpHandlers())
            server.start()
            mcpServer = server
        } else {
            mcpServer?.stop()
            mcpServer = nil
        }
    }

    /// Tool handlers bound to the store (FluxDown 12-tool MCP model).
    /// Tool handlers bound to the store. Every store access hops to the main
    /// actor: `MCPServer.process` runs on its own `DispatchQueue`, and reading
    /// `tasks` / calling `pause` there used to race with UI mutations.
    func mcpHandlers() -> [String: MCPServer.ToolHandler] {
        let timeoutMessage = "error: main actor timeout"
        return [
            "add_download": { [weak self] args in
                guard let self, let url = args["url"] as? String, !url.isEmpty else {
                    return "error: missing url"
                }
                let name = args["name"] as? String
                let mirrors = args["mirrors"] as? [String] ?? []
                return runOnMainActor {
                    self.add(urlString: url, name: name, mirrors: mirrors)
                    return "ok: enqueued \(url)"
                } ?? timeoutMessage
            },
            "list_tasks": { [weak self] args in
                guard let self else { return "error: store unavailable" }
                return runOnMainActor {
                    var tasks = self.tasks
                    if let state = args["state"] as? String {
                        tasks = tasks.filter { MDMStatus($0.state).rawValue == state }
                    }
                    if let queue = args["queue"] as? String {
                        tasks = tasks.filter { $0.queueName == queue }
                    }
                    if let category = args["category"] as? String {
                        tasks = tasks.filter {
                            ($0.category ?? MDMCategory.categorize(fileName: $0.name).rawValue) == category
                        }
                    }
                    if let q = (args["query"] as? String)?.lowercased(), !q.isEmpty {
                        tasks = tasks.filter {
                            $0.name.lowercased().contains(q) || $0.source.absoluteString.lowercased().contains(q)
                        }
                    }
                    let lines = tasks.map {
                        "\($0.id.uuidString) [\($0.state.rawValue)] \($0.name) " +
                        "(\($0.progress.downloadedBytes)/\($0.progress.totalBytes))"
                    }
                    return lines.isEmpty ? "no tasks" : lines.joined(separator: "\n")
                } ?? timeoutMessage
            },
            "pause_task": { [weak self] args in
                guard let self, let id = Self.taskID(from: args) else { return "error: missing id" }
                return runOnMainActor { self.pause(id); return "ok" } ?? timeoutMessage
            },
            "resume_task": { [weak self] args in
                guard let self, let id = Self.taskID(from: args) else { return "error: missing id" }
                return runOnMainActor { self.resume(id); return "ok" } ?? timeoutMessage
            },
            "remove_task": { [weak self] args in
                guard let self, let id = Self.taskID(from: args) else { return "error: missing id" }
                return runOnMainActor { self.remove(id); return "ok" } ?? timeoutMessage
            },
            "start_queue": { [weak self] _ in
                guard let self else { return "error: store unavailable" }
                return runOnMainActor { self.resumeAll(); return "ok" } ?? timeoutMessage
            },
            "stop_queue": { [weak self] _ in
                guard let self else { return "error: store unavailable" }
                return runOnMainActor { self.pauseAll(); return "ok" } ?? timeoutMessage
            },
        ]
    }

    static func taskID(from args: [String: Any]) -> UUID? {
        guard let s = args["id"] as? String else { return nil }
        return UUID(uuidString: s)
    }
}
