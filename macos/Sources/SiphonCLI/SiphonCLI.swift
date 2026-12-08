import Foundation

/// Siphon command-line interface. Talks to the loopback Automation API; never
/// touches tasks.json directly. Stable exit codes: 0 success, 1 usage error,
/// 2 connection failure, 3 API error, 4 authentication failure.
struct SiphonCLI {
    static let endpoint = URL(string: "http://127.0.0.1:17801")!
    static let token = ProcessInfo.processInfo.environment["SIPHON_TOKEN"] ?? ""

    /// The CLI ships as `Siphon.app/Contents/MacOS/SiphonCLI`, so `Bundle.main`
    /// resolves to the app bundle and reports the same version the app shows.
    /// A literal here used to drift (it still said 0.5.1 while the app was 0.6.4);
    /// when run straight out of `.build` there is no bundle, and "dev" is the
    /// honest answer.
    static var version: String {
        (Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String)
            .flatMap { $0.isEmpty ? nil : $0 } ?? "dev"
    }

    static func main() async {
        let args = Array(CommandLine.arguments.dropFirst())
        guard let command = args.first else {
            printUsage()
            exit(1)
        }

        do {
            switch command {
            case "add":
                try await add(Array(args.dropFirst()))
            case "list":
                try await list(Array(args.dropFirst()))
            case "get", "info":
                try await showTask(Array(args.dropFirst()))
            case "status":
                try await status()
            case "pause", "resume":
                try await action(command, Array(args.dropFirst()))
            // `start`/`stop` are the CLI-side aliases the rest of the contract uses.
            case "start":
                try await action("resume", Array(args.dropFirst()))
            case "stop":
                try await action("pause", Array(args.dropFirst()))
            case "priority":
                try await priority(Array(args.dropFirst()))
            case "pause-all":
                try await simple("pause-all")
            case "resume-all":
                try await simple("resume-all")
            case "remove-completed":
                try await simple("remove-completed")
            case "queues":
                try await printJSON("/queues")
            case "config":
                try await printJSON("/config")
            case "config-set":
                try await configSet(Array(args.dropFirst()))
            case "remove", "delete":
                try await action(command, Array(args.dropFirst()))
            case "start-queue":
                try await queue("start_queue", Array(args.dropFirst()))
            case "stop-queue":
                try await queue("stop_queue", Array(args.dropFirst()))
            case "queue-start":
                try await queue("start_queue", Array(args.dropFirst()))
            case "queue-stop":
                try await queue("stop_queue", Array(args.dropFirst()))
            case "torrents":
                try await printJSON("/torrents")
            case "torrent-info":
                try await printJSON("/torrents/\(try requireID(Array(args.dropFirst())))")
            case "torrent-select":
                try await torrentSelect(Array(args.dropFirst()))
            case "torrent-rename":
                try await torrentRename(Array(args.dropFirst()))
            case "torrent-recheck":
                try await torrentRecheck(Array(args.dropFirst()))
            case "video-info":
                try await videoInfo(Array(args.dropFirst()))
            case "api-status":
                try await printJSON("/ping")
            case "schema":
                try await schema()
            case "--version", "-v":
                print("Siphon CLI \(Self.version)")
            default:
                print("Unknown command: \(command)")
                printUsage()
                exit(1)
            }
        } catch CLIError.connection {
            FileHandle.standardError.write("error: cannot connect to Siphon. Is the app running?\n".data(using: .utf8)!)
            exit(2)
        } catch CLIError.auth {
            FileHandle.standardError.write("error: unauthorized. Set SIPHON_TOKEN or check Settings → Integration.\n".data(using: .utf8)!)
            exit(4)
        } catch CLIError.api(let msg) {
            FileHandle.standardError.write("error: \(msg)\n".data(using: .utf8)!)
            exit(3)
        } catch {
            FileHandle.standardError.write("error: \(error.localizedDescription)\n".data(using: .utf8)!)
            exit(3)
        }
    }

    static func printUsage() {
        print("""
        Siphon CLI — manage downloads from the terminal

        Usage: siphon <command> [options]

        Commands:
          add <url> [--name <name>] [--dir <path>] [--category <cat>] [--queue <q>] [--later]
          list [--state <state>] [--queue <q>] [--category <cat>] [--query <text>] [--json]
          get <id> | info <id>
          status
          pause <id> | stop <id>
          resume <id> | start <id>
          priority <id> <n>
          pause-all
          resume-all
          remove <id>
          delete <id>
          remove-completed
          start-queue [name] | stop-queue [name]
          queue-start [name] | queue-stop [name]
          queues
          config
          config-set [--global-concurrent N] [--speed-limit BYTES|""] [--dir PATH] [--conflict-policy POLICY]
          torrents
          torrent-info <id>
          torrent-select <id> <index...>
          torrent-rename <id> <index> <new-path>
          torrent-recheck <id>
          video-info <url> [--quality auto|1080p|720p|480p|audio]
          api-status
          schema
          --version

        Environment:
          SIPHON_TOKEN   Loopback API token (Settings → Integration)
        """)
    }

    // MARK: - Commands

    static func add(_ args: [String]) async throws {
        guard let url = args.first else {
            FileHandle.standardError.write("error: missing url\n".data(using: .utf8)!)
            exit(1)
        }
        var payload: [String: Any] = ["url": url]
        var rest = Array(args.dropFirst())
        while !rest.isEmpty {
            let flag = rest.removeFirst()
            switch flag {
            case "--name": payload["name"] = rest.removeFirst()
            case "--dir": payload["dir"] = rest.removeFirst()
            case "--category": payload["category"] = rest.removeFirst()
            case "--queue": payload["queue"] = rest.removeFirst()
            case "--later": payload["later"] = true
            default: break
            }
        }
        let result = try await post("/add", payload)
        if let id = result["id"] as? String {
            print("ok: added \(id)")
        } else {
            print("ok: added")
        }
    }

    static func list(_ args: [String]) async throws {
        var query: [String: Any] = [:]
        var rest = args
        var jsonOutput = false
        while !rest.isEmpty {
            let flag = rest.removeFirst()
            switch flag {
            case "--state": query["state"] = rest.removeFirst()
            case "--queue": query["queue"] = rest.removeFirst()
            case "--category": query["category"] = rest.removeFirst()
            case "--query": query["query"] = rest.removeFirst()
            case "--json": jsonOutput = true
            default: break
            }
        }
        let result = try await get("/tasks", query: query)
        if jsonOutput {
            let data = try JSONSerialization.data(withJSONObject: result, options: .prettyPrinted)
            print(String(data: data, encoding: .utf8) ?? "{}")
            return
        }
        guard let tasks = result["tasks"] as? [[String: Any]] else {
            print("no tasks")
            return
        }
        for t in tasks {
            let id = t["id"] as? String ?? ""
            let name = t["name"] as? String ?? ""
            let state = t["state"] as? String ?? ""
            let downloaded = t["downloaded"] as? Int64 ?? 0
            let total = t["total"] as? Int64 ?? 0
            print("\(id) [\(state)] \(name) (\(formatBytes(downloaded))/\(formatBytes(total)))")
        }
    }

    static func action(_ name: String, _ args: [String]) async throws {
        guard let id = args.first else {
            FileHandle.standardError.write("error: missing task id\n".data(using: .utf8)!)
            exit(1)
        }
        _ = try await post("/\(name)", ["id": id])
        print("ok")
    }

    /// A POST that needs no arguments (pause-all, remove-completed, …).
    static func simple(_ path: String) async throws {
        _ = try await post("/\(path)", [:])
        print("ok")
    }

    static func requireID(_ args: [String]) throws -> String {
        guard let id = args.first, !id.isEmpty else {
            FileHandle.standardError.write("error: missing task id\n".data(using: .utf8)!)
            exit(1)
        }
        return id
    }

    /// `get` / `info`: one task's full record, JSON so scripts can read it.
    static func showTask(_ args: [String]) async throws {
        let id = try requireID(args)
        let result = try await get("/tasks/\(id)")
        printJSONObject(result)
    }

    /// Global status: liveness, speed and state counts from the task list.
    static func status() async throws {
        let result = try await get("/tasks")
        let tasks = result["tasks"] as? [[String: Any]] ?? []
        var counts: [String: Int] = [:]
        var total: Int64 = 0
        for t in tasks {
            let state = t["state"] as? String ?? "unknown"
            counts[state, default: 0] += 1
            total += (t["total"] as? Int64) ?? 0
        }
        let ping = (try? await get("/ping")) ?? [:]
        print("app: \(ping["app"] as? String ?? "Siphon")")
        print("tasks: \(tasks.count)  total: \(formatBytes(total))")
        for key in counts.keys.sorted() {
            print("  \(key): \(counts[key]!)")
        }
    }

    static func priority(_ args: [String]) async throws {
        let id = try requireID(args)
        guard args.count > 1, let n = Int(args[1]) else {
            FileHandle.standardError.write("error: missing priority\n".data(using: .utf8)!)
            exit(1)
        }
        _ = try await post("/priority", ["id": id, "priority": n])
        print("ok")
    }

    static func configSet(_ args: [String]) async throws {
        var payload: [String: Any] = [:]
        var rest = args
        while !rest.isEmpty {
            let flag = rest.removeFirst()
            switch flag {
            case "--global-concurrent":
                if !rest.isEmpty, let n = Int(rest.removeFirst()) { payload["globalConcurrent"] = n }
            case "--speed-limit":
                if !rest.isEmpty { payload["speedLimit"] = rest.removeFirst() }
            case "--dir":
                if !rest.isEmpty { payload["downloadDirectory"] = rest.removeFirst() }
            case "--conflict-policy":
                if !rest.isEmpty { payload["conflictPolicy"] = rest.removeFirst() }
            default:
                FileHandle.standardError.write("error: unknown option \(flag)\n".data(using: .utf8)!)
                exit(1)
            }
        }
        guard !payload.isEmpty else {
            FileHandle.standardError.write("error: nothing to set\n".data(using: .utf8)!)
            exit(1)
        }
        let result = try await post("/config", payload)
        printJSONObject(result)
    }

    static func torrentSelect(_ args: [String]) async throws {
        let id = try requireID(args)
        let indexes = args.dropFirst().compactMap { Int($0) }
        guard !indexes.isEmpty else {
            FileHandle.standardError.write("error: missing file indexes\n".data(using: .utf8)!)
            exit(1)
        }
        _ = try await post("/torrent/select", ["id": id, "indexes": indexes])
        print("ok")
    }

    static func torrentRename(_ args: [String]) async throws {
        let id = try requireID(args)
        guard args.count > 2, let index = Int(args[1]) else {
            FileHandle.standardError.write("error: use torrent-rename <id> <index> <new-path>\n".data(using: .utf8)!)
            exit(1)
        }
        let newPath = args[2]
        _ = try await post("/torrent/rename", ["id": id, "index": index, "newPath": newPath])
        print("ok")
    }

    static func torrentRecheck(_ args: [String]) async throws {
        let id = try requireID(args)
        _ = try await post("/torrent/recheck", ["id": id])
        print("ok")
    }

    static func videoInfo(_ args: [String]) async throws {
        guard let url = args.first, !url.isEmpty else {
            FileHandle.standardError.write("error: missing url\n".data(using: .utf8)!)
            exit(1)
        }
        var payload: [String: Any] = ["url": url]
        var rest = Array(args.dropFirst())
        while !rest.isEmpty {
            let flag = rest.removeFirst()
            if flag == "--quality", !rest.isEmpty { payload["quality"] = rest.removeFirst() }
        }
        let result = try await post("/video/info", payload)
        printJSONObject(result)
    }

    static func printJSONObject(_ result: [String: Any]) {
        let data = try? JSONSerialization.data(withJSONObject: result,
                                               options: [.prettyPrinted, .sortedKeys])
        print(String(data: data ?? Data(), encoding: .utf8) ?? "{}")
    }

    static func printJSON(_ path: String) async throws {
        let result = try await get(path)
        let data = try JSONSerialization.data(withJSONObject: result,
                                              options: [.prettyPrinted, .sortedKeys])
        print(String(data: data, encoding: .utf8) ?? "{}")
    }

    static func queue(_ action: String, _ args: [String]) async throws {
        var payload: [String: Any] = ["action": action]
        if let name = args.first, !name.isEmpty { payload["name"] = name }
        _ = try await post("/queue", payload)
        print("ok")
    }

    static func schema() async throws {
        let result = try await get("/schema")
        let doc = (result["schema"] as? [String: Any]) ?? result
        let data = try JSONSerialization.data(withJSONObject: doc,
                                              options: [.prettyPrinted, .sortedKeys])
        print(String(data: data, encoding: .utf8) ?? "{}")
    }

    // MARK: - HTTP

    static func post(_ path: String, _ body: [String: Any]) async throws -> [String: Any] {
        var req = URLRequest(url: endpoint.appendingPathComponent(path))
        req.httpMethod = "POST"
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        if !token.isEmpty { req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization") }
        req.httpBody = try JSONSerialization.data(withJSONObject: body)
        return try await send(req)
    }

    static func get(_ path: String, query: [String: Any] = [:]) async throws -> [String: Any] {
        var comps = URLComponents(url: endpoint.appendingPathComponent(path), resolvingAgainstBaseURL: false)!
        if !query.isEmpty {
            comps.queryItems = query.map { URLQueryItem(name: $0.key, value: "\($0.value)") }
        }
        var req = URLRequest(url: comps.url!)
        if !token.isEmpty { req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization") }
        return try await send(req)
    }

    static func send(_ req: URLRequest) async throws -> [String: Any] {
        let (data, response): (Data, URLResponse)
        do {
            (data, response) = try await URLSession.shared.data(for: req)
        } catch {
            throw CLIError.connection
        }
        guard let http = response as? HTTPURLResponse else { throw CLIError.connection }
        if http.statusCode == 401 { throw CLIError.auth }
        guard let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else {
            throw CLIError.api("invalid response")
        }
        if http.statusCode >= 400 {
            let errObj = obj["error"] as? [String: Any]
            let msg = errObj?["message"] as? String
                ?? obj["error"] as? String
                ?? obj["note"] as? String ?? "HTTP \(http.statusCode)"
            let code = (obj["code"] as? String) ?? (errObj?["code"] as? String)
            throw CLIError.api(code.map { "\($0): \(msg)" } ?? msg)
        }
        return obj
    }

    static func formatBytes(_ n: Int64) -> String {
        if n <= 0 { return "0 B" }
        let units = ["B", "KB", "MB", "GB", "TB"]
        var value = Double(n), i = 0
        while value >= 1024 && i < units.count - 1 { value /= 1024; i += 1 }
        return String(format: "%.1f %@", value, units[i])
    }

    enum CLIError: Error {
        case connection, auth, api(String)
    }
}

@main
struct SiphonCLIMain {
    static func main() async {
        await SiphonCLI.main()
    }
}
