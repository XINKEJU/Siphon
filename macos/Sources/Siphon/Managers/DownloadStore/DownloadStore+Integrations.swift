import Foundation

// MARK: - 集成开关（剪贴板 / 浏览器接管 / MDXP）

extension DownloadStore {
    /// Integration switches are user preferences, so they must survive relaunch.
    /// Restore through the same setters used by Settings to avoid a second
    /// listener/server instance getting out of sync with the published state.
    func restoreIntegrations() {
        let d = UserDefaults.standard
        if d.bool(forKey: PreferenceKey.browserCapture) { setBrowserCaptureEnabled(true) }
        if d.bool(forKey: PreferenceKey.clipboardEnabled) { setClipboardEnabled(true) }
        if d.bool(forKey: PreferenceKey.mcpEnabled) { setMCPEnabled(true) }
        if d.bool(forKey: PreferenceKey.mdxpEnabled) { setMDXPEnabled(true) }
        // Smart detection defaults to on; only turn off if explicitly disabled.
        let smartKey = PreferenceKey.clipboardSmartDetection
        let smart = d.object(forKey: smartKey) == nil || d.bool(forKey: smartKey)
        clipboardSmartDetection = smart
        clipboard.smartDetection = smart
        // MDM registers its helper for the browsers installed at every start.
        // Do the same so a moved gateway or a browser added later heals itself.
        if browserCaptureEnabled { NativeMessagingHostInstaller.repairIfNeeded() }
    }

    // MARK: - integrations
    public func setClipboardEnabled(_ on: Bool) {
        clipboardEnabled = on
        UserDefaults.standard.set(on, forKey: PreferenceKey.clipboardEnabled)
        clipboard.setEnabled(on)
    }

    public func setClipboardSmartDetection(_ on: Bool) {
        clipboardSmartDetection = on
        clipboard.smartDetection = on
        UserDefaults.standard.set(on, forKey: PreferenceKey.clipboardSmartDetection)
    }

    public func setBrowserCaptureEnabled(_ on: Bool) {
        browserCaptureEnabled = on
        UserDefaults.standard.set(on, forKey: PreferenceKey.browserCapture)
        refreshControlServer()
        // Turning capture on is the moment a user expects the helper to be in
        // place; repair is a no-op until an extension ID has been saved.
        if on { NativeMessagingHostInstaller.repairIfNeeded() }
    }

    /// Private-window downloads: keep the rows across restarts (default) or let
    /// them disappear at quit, like the browser's own private history.
    public func setKeepPrivateDownloads(_ on: Bool) {
        UserDefaults.standard.set(on, forKey: PreferenceKey.keepPrivate)
        save()
    }

    /// MDXP bridge toggle. It shares the loopback control port with browser
    /// capture, so either feature being on keeps one server alive.
    public func setMDXPEnabled(_ on: Bool) {
        mdxpEnabled = on
        UserDefaults.standard.set(on, forKey: PreferenceKey.mdxpEnabled)
        refreshControlServer()
    }

    func refreshControlServer() {
        guard browserCaptureEnabled || mdxpEnabled else {
            nativeMessaging?.stop()
            nativeMessaging = nil
            storeMDXPBackend = nil
            // No listener means no reason to leave a token file behind.
            LocalAuthToken.unpublishBootstrapFile()
            return
        }
        // The NM gateway is launched by the browser as a separate process and
        // cannot inherit in-memory state, so publish the token out of band.
        LocalAuthToken.publishBootstrapFile()
        // The loopback server is shared by browser capture and MDXP, so it is
        // created once when either feature turns on and kept alive while either
        // remains enabled.
        if nativeMessaging == nil {
            let server = NativeMessagingServer()
            server.start(onURL: { [weak self] url, options, checksum, mirrors in
                Task { @MainActor in
                    // Browser-intercepted downloads get a priority boost.
                    self?.add(urlString: url, options: options, checksum: checksum,
                              mirrors: mirrors, priority: 1)
                }
            }, api: { [weak self] method, path, body in
                // This closure runs on the server's private queue. The store is
                // @MainActor @Observable, so hop before touching any task state.
                guard let self else {
                    return Data(AutomationError
                        .internalError("store released").body().utf8)
                }
                return runOnMainActor {
                    self.handleRESTAPI(method: method, path: path, body: body)
                } ?? Data(AutomationError
                    .internalError("main actor timeout").body().utf8)
            })
            nativeMessaging = server
        }
        guard let server = nativeMessaging else { return }
        // Torrent snapshots / yt-dlp resolution await real work; hand those
        // paths to the async surface so the main actor is never blocked by the
        // synchronous REST hop.
        server.setAsyncAPIHandler { [weak self] method, path, body in
            guard let self else { return nil }
            return await self.handleAsyncREST(method: method, path: path, body: body)
        }
        // Retried POSTs with the same Idempotency-Key replay the first answer.
        server.setIdempotency(AutomationService.shared.idempotency)
        // Legacy `/add` answers before the task exists; refuse URLs we cannot
        // route right now so the caller keeps its own download instead.
        server.setURLValidator { [weak self] url in
            guard let self else { return false }
            return runOnMainActor { self.canAcceptBrowserURL(url) } ?? false
        }
        // Attach or detach the MDXP handler + device-token verifier on every
        // refresh, so toggling MDXP off (while browser capture keeps the shared
        // server alive) actually closes the /mdxp surface.
        if mdxpEnabled {
            let backend = storeMDXPBackend ?? StoreMDXPBackend(store: self)
            storeMDXPBackend = backend
            let bridge = MDXPBridge(backend: backend)
            server.setMDXPHandler { body in bridge.handle(body) }
            // Paired remote devices authenticate with their device token.
            server.setAdditionalTokenVerifier { presented in
                RemotePairing.shared.verify(presented: presented)
            }
        } else {
            server.setMDXPHandler(nil)
            server.setAdditionalTokenVerifier(nil)
        }
    }

    func handleDetectedURL(_ url: URL, isDefinite: Bool) {
        let notifyMode = UserDefaults.standard.string(forKey: PreferenceKey.clipboardMode) ?? "notify"
        let filename = url.lastPathComponent.isEmpty ? nil : url.lastPathComponent

        if notifyMode == "auto" {
            // Legacy: auto-create paused task with priority boost for clipboard captures.
            // Route through the same categorized/unique destination logic as an
            // explicit add: raw lastPathComponent used to bypass both, so a
            // capture could overwrite an existing file or sit outside the
            // configured category folder.
            let raw = url.lastPathComponent.isEmpty ? "download" : url.lastPathComponent
            let dir = categorizedDirectory(for: raw)
            guard let destination = uniqueDestination(for: raw, in: dir) else { return }
            var t = DownloadTask(source: url, destination: destination)
            t.state = .paused
            t.priority = 1
            add(t)
        } else {
            // Default: show notification with download action
            SystemPresence.shared.showClipboardNotification(url: url, filename: filename)
        }
    }
}
