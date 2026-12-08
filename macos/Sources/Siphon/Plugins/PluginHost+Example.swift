import Foundation
import JavaScriptCore
import OSLog

extension PluginHost {

    // MARK: - example plugin

    /// Write a commented example plugin (API v2) into the plugin directory and
    /// reload. Existing files are left untouched. Returns the directory URL.
    @discardableResult
    public func createExamplePlugin() -> URL? {
        let dir = ensurePluginsDirectory().appendingPathComponent("example-rewriter",
                                                                  isDirectory: true)
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        let manifest = """
        {
          "name": "示例：直链改写",
          "version": "1.1",
          "apiVersion": 2,
          "priority": 10,
          "match": ["example.com/download/*"],
          "script": "main.js",
          "permissions": ["network:example.com"]
        }
        """
        let script = """
        // 示例插件（API v2）：把页面链接改写成 CDN 直链，并附带请求头、
        // 备用镜像、校验和与目标队列。返回值里的所有字段都是可选的。
        //
        // 可用能力：
        //   storage.get/set/remove/keys —— 每个插件独立的持久化 KV（≤256 KiB）
        //   fetchSync(url, {method, headers, body})
        //     —— 仅限 manifest.permissions 里的 "network:host"，
        //        8 秒超时、2 MiB 上限、不自动跟随重定向。
        function resolve(url, headers) {
          // 简单的持久化缓存：远端配置只取一次。
          var token = storage.get("token");
          if (!token) {
            var r = fetchSync("https://example.com/api/token");
            if (r && r.ok && r.body) {
              token = r.body.trim();
              storage.set("token", token);
            }
          }
          var direct = url.replace("/download/", "/cdn/");
          return {
            url: direct,
            headers: Object.assign({}, headers, { Referer: "https://example.com/" }),
            name: "example.bin",
            mirrors: [direct + "?mirror=1", direct + "?mirror=2"],
            checksum: "sha256:0000000000000000000000000000000000000000000000000000000000000000",
            queue: "Default"
          };
        }
        """
        let manifestURL = dir.appendingPathComponent("manifest.json")
        let scriptURL = dir.appendingPathComponent("main.js")
        if !FileManager.default.fileExists(atPath: manifestURL.path) {
            try? manifest.write(to: manifestURL, atomically: true, encoding: .utf8)
        }
        if !FileManager.default.fileExists(atPath: scriptURL.path) {
            try? script.write(to: scriptURL, atomically: true, encoding: .utf8)
        }
        reload()
        return dir
    }

}
