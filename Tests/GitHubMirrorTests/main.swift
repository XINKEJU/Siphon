import Foundation

var failures = 0
func check(_ condition: Bool, _ label: String, _ detail: String = "") {
    if condition { print("PASS  \(label)") }
    else { failures += 1; print("FAIL  \(label)\(detail.isEmpty ? "" : " — \(detail)")") }
}

func url(_ string: String) -> URL { URL(string: string)! }

let release = url("https://github.com/owner/repo/releases/download/v1.2.3/app.dmg")
let raw = url("https://raw.githubusercontent.com/owner/repo/main/path/file.txt")
let api = url("https://api.github.com/repos/owner/repo")
let other = url("https://example.com/file.zip")
let withAuth = url("https://user:pass@github.com/owner/repo/releases/download/v1/file.bin")

let releaseCandidates = GitHubMirrorResolver.candidates(for: release)
check(releaseCandidates.first == release, "official URL stays first")
check(releaseCandidates.count == 4, "three proxy candidates appended", "\(releaseCandidates.count)")
check(releaseCandidates.dropFirst().allSatisfy { $0.absoluteString.hasPrefix("https://gh") || $0.absoluteString.contains("fastgit") },
      "mirrors point to configured hosts")
check(releaseCandidates.allSatisfy { $0.host != "api.github.com" }, "no API rewrite")

let rawCandidates = GitHubMirrorResolver.candidates(for: raw)
check(rawCandidates.count == 5, "raw gets proxy + jsdelivr", "\(rawCandidates.count)")
check(rawCandidates.contains(url("https://fastly.jsdelivr.net/gh/owner/repo@main/path/file.txt")),
      "jsdelivr path is owner/repo@ref/path")
check(GitHubMirrorResolver.candidates(for: api).count == 1, "API URLs are never mirrored")
check(GitHubMirrorResolver.candidates(for: other).count == 1, "unrelated hosts are untouched")
check(GitHubMirrorResolver.candidates(for: withAuth).count == 1, "credential URLs are not mirrored")
check(GitHubMirrorResolver.candidates(for: release, enabled: false).count == 1, "disabled → official only")
check(GitHubMirrorResolver.candidates(for: release, mirrors: nil).count == 1, "nil mirror list → official only")

let custom = [GitHubMirrorResolver.Mirror(.proxy, "https://mirror.example/"),
              GitHubMirrorResolver.Mirror(.proxy, "https://mirror.example"),
              GitHubMirrorResolver.Mirror(.jsdelivr, "https://cdn.example/gh")]
let deduped = GitHubMirrorResolver.candidates(for: release, mirrors: custom)
check(deduped.count == 2, "duplicate mirrors are collapsed", "\(deduped.count)")
check(deduped[1].absoluteString == "https://mirror.example/\(release.absoluteString)",
      "proxy mirrors prefix the full URL")

let bad = GitHubMirrorResolver.Mirror(.proxy, "https://user:pass@evil.example/?a=1")
check(!GitHubMirrorResolver.isValidBase(bad.base), "credentials/query rejected in mirror base")
check(GitHubMirrorResolver.candidates(for: release, mirrors: [bad]).count == 1,
      "invalid mirror base is ignored")

print(failures == 0 ? "GITHUB MIRROR TESTS PASSED" : "GITHUB MIRROR TESTS FAILED: \(failures)")
exit(failures == 0 ? 0 : 1)
