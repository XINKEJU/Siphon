import Foundation

// Offline tests for UpdateChecker's pure logic (no network, no bundle).
var pass = 0, fail = 0
func check(_ name: String, _ cond: Bool) {
    if cond { pass += 1 } else { fail += 1; print("FAIL: \(name)") }
}

// isNewer
check("isNewer patch bump", UpdateChecker.isNewer("1.2.3", than: "1.2.2"))
check("isNewer minor bump", UpdateChecker.isNewer("1.10", than: "1.9"))
check("isNewer major bump", UpdateChecker.isNewer("2.0", than: "1.9.9"))
check("isNewer equal", !UpdateChecker.isNewer("1.2.3", than: "1.2.3"))
check("isNewer older", !UpdateChecker.isNewer("1.2.2", than: "1.2.3"))
check("isNewer shorter version not newer", !UpdateChecker.isNewer("1.2", than: "1.2.0"))
check("isNewer longer version newer", UpdateChecker.isNewer("1.2.1", than: "1.2"))
check("isNewer non-numeric segment", UpdateChecker.isNewer("1.2.3-beta", than: "1.2.3-alpha"))

// parseFeed: direct object
let direct = Data(#"{"version":"2.0.1","url":"https://example.com/Siphon.zip","sha256":"ABCD","notes":"hi"}"#.utf8)
guard let info = UpdateChecker.parseFeed(direct) else {
    fatalError("parseFeed direct failed")
}
check("parseFeed direct version", info.version == "2.0.1")
check("parseFeed direct url", info.url == "https://example.com/Siphon.zip")
check("parseFeed direct sha256", info.sha256 == "ABCD")
check("parseFeed direct notes", info.notes == "hi")

// parseFeed: wrapped {"update": {...}}
let wrapped = Data(#"{"update":{"version":"3.0","url":"https://example.com/b.zip"}}"#.utf8)
guard let w = UpdateChecker.parseFeed(wrapped) else {
    fatalError("parseFeed wrapped failed")
}
check("parseFeed wrapped", w.version == "3.0" && w.url == "https://example.com/b.zip")

// parseFeed: invalid
check("parseFeed empty data", UpdateChecker.parseFeed(Data()) == nil)
check("parseFeed missing url", UpdateChecker.parseFeed(Data(#"{"version":"1.0"}"#.utf8)) == nil)
check("parseFeed missing version", UpdateChecker.parseFeed(Data(#"{"url":"https://x"}"#.utf8)) == nil)
check("parseFeed garbage", UpdateChecker.parseFeed(Data("not json".utf8)) == nil)
check("parseFeed array", UpdateChecker.parseFeed(Data("[1,2]".utf8)) == nil)

// Update source policy (regression: http:// and file:// were accepted, and the
// optional hash was trusted from that same feed — a supply-chain RCE path).
check("https update source accepted",
      UpdateChecker.trustedURL("https://example.com/latest.json") != nil)
check("http update source rejected",
      UpdateChecker.trustedURL("http://example.com/latest.json") == nil)
check("file update source rejected",
      UpdateChecker.trustedURL("file:///tmp/latest.json") == nil)
check("loopback update source rejected",
      UpdateChecker.trustedURL("https://127.0.0.1/latest.json") == nil)
check("private IPv4 update source rejected",
      UpdateChecker.trustedURL("https://192.168.1.5/latest.json") == nil)
check("link-local update source rejected",
      UpdateChecker.trustedURL("https://169.254.169.254/latest.json") == nil)
check("localhost update source rejected",
      UpdateChecker.trustedURL("https://localhost/latest.json") == nil)
check("embedded credentials rejected",
      UpdateChecker.trustedURL("https://user:pass@example.com/latest.json") == nil)
check("nonstandard port rejected",
      UpdateChecker.trustedURL("https://example.com:8443/latest.json") == nil)
check("empty update source rejected", UpdateChecker.trustedURL("") == nil)

let digest = String(repeating: "a", count: 64)
check("valid SHA-256 accepted", UpdateChecker.isValidSHA256(digest))
check("uppercase SHA-256 accepted", UpdateChecker.isValidSHA256(digest.uppercased()))
check("placeholder digest rejected", !UpdateChecker.isValidSHA256("ABCD"))
check("missing digest rejected", !UpdateChecker.isValidSHA256(nil))
check("short digest rejected", !UpdateChecker.isValidSHA256(String(repeating: "a", count: 63)))
check("non-hex digest rejected",
      !UpdateChecker.isValidSHA256(String(repeating: "z", count: 64)))

// sha256Hex of a small file ("abc" → known digest)
let tmp = FileManager.default.temporaryDirectory
    .appendingPathComponent("siphon-update-test-\(UUID().uuidString).txt")
try! Data("abc".utf8).write(to: tmp)
check("sha256Hex known digest",
      UpdateChecker.sha256Hex(of: tmp)
      == "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")
check("sha256Hex missing file empty", UpdateChecker.sha256Hex(
    of: tmp.appendingPathExtension("nope")) == "")
try? FileManager.default.removeItem(at: tmp)

// GitHub Releases payload (the shipped default source).
let hex = String(repeating: "b", count: 64)
let releaseJSON = """
{"tag_name":"v0.7.0","html_url":"https://github.com/XINKEJU/Siphon/releases/tag/v0.7.0",
 "body":"- 设置合并；主题名中文化","draft":false,"prerelease":false,
 "assets":[
  {"name":"checksums.txt","browser_download_url":"https://github.com/x/X/checksums.txt"},
  {"name":"Siphon-0.7.0.zip","browser_download_url":"https://github.com/x/Siphon-0.7.0.zip",
   "digest":"sha256:\(hex.uppercased())"}
 ]}
"""
guard let gh = UpdateChecker.parseGitHubRelease(Data(releaseJSON.utf8)) else {
    fatalError("parseGitHubRelease failed")
}
check("github strips the v prefix", gh.version == "0.7.0")
check("github picks the app zip, not checksums.txt",
      gh.url == "https://github.com/x/Siphon-0.7.0.zip")
check("github takes the asset digest as sha256", gh.sha256 == hex)
check("github keeps release notes", gh.notes?.contains("设置合并") == true)
check("github records the release page",
      gh.pageURL == "https://github.com/XINKEJU/Siphon/releases/tag/v0.7.0")
check("github origin is github", gh.origin == .github)
check("github release newer than 0.6.2", UpdateChecker.isNewer(gh.version, than: "0.6.2"))

// Drafts and prereleases must never be offered, and an unusable digest must
// degrade to "open the page" rather than to an unchecked install.
check("prerelease ignored", UpdateChecker.parseGitHubRelease(Data(
    #"{"tag_name":"v1.0","prerelease":true,"html_url":"https://github.com/x/y"}"#.utf8)) == nil)
check("draft ignored", UpdateChecker.parseGitHubRelease(Data(
    #"{"tag_name":"v1.0","draft":true,"html_url":"https://github.com/x/y"}"#.utf8)) == nil)
check("release without assets keeps the page",
      UpdateChecker.parseGitHubRelease(Data(
        #"{"tag_name":"v1.0","html_url":"https://github.com/x/y","body":"n"}"#.utf8))?
        .url == "https://github.com/x/y")
check("sha512 digest is not a sha256",
      UpdateChecker.sha256Digest("sha512:" + String(repeating: "c", count: 128)) == nil)
check("bare hex digest rejected", UpdateChecker.sha256Digest(hex) == nil)
check("uppercase algorithm accepted",
      UpdateChecker.sha256Digest("SHA256:" + hex) == hex)

// releases.atom fallback: the REST API is rate-limited per IP, so a 403 must
// still yield a version (without an asset digest, hence "open the page").
let atom = """
<?xml version="1.0" encoding="UTF-8"?>
<feed xmlns="http://www.w3.org/2005/Atom">
 <entry><id>tag:github.com,2008:Repository/1/v0.6.0</id>
  <link rel="alternate" href="https://github.com/XINKEJU/Siphon/releases/tag/v0.6.0"/>
  <title>Siphon 0.6.0</title></entry>
 <entry><link href="https://github.com/XINKEJU/Siphon/releases/tag/v0.5.1"/></entry>
</feed>
"""
let feedInfo = UpdateChecker.parseGitHubAtom(Data(atom.utf8), repo: "XINKEJU/Siphon")
check("atom fallback yields the newest tag", feedInfo?.version == "0.6.0")
check("atom fallback points at the release page",
      feedInfo?.url == "https://github.com/XINKEJU/Siphon/releases/tag/v0.6.0")
check("atom fallback has no digest", feedInfo?.sha256 == nil)
check("atom fallback is github origin", feedInfo?.origin == .github)
check("atom without tags rejected",
      UpdateChecker.parseGitHubAtom(Data("<feed/>".utf8), repo: "XINKEJU/Siphon") == nil)

// The Atom entry carries the release body as escaped HTML; the About page shows
// it, so it must come out as text rather than as `&lt;h2&gt;`.
let atomWithBody = """
<feed><entry><link href="https://github.com/XINKEJU/Siphon/releases/tag/v0.7.0"/>
<content type="html">&lt;h2&gt;新功能&lt;/h2&gt;
&lt;ul&gt;&lt;li&gt;&lt;strong&gt;检查更新&lt;/strong&gt;默认走 GitHub&lt;/li&gt;
&lt;li&gt;主题名显示中文&lt;/li&gt;&lt;/ul&gt;</content></entry></feed>
"""
let bodyInfo = UpdateChecker.parseGitHubAtom(Data(atomWithBody.utf8), repo: "XINKEJU/Siphon")
check("atom keeps the raw tag", bodyInfo?.tag == "v0.7.0")
check("atom notes drop the markup", bodyInfo?.notes?.contains("<h2>") == false)
check("atom notes unescape entities", bodyInfo?.notes?.contains("新功能") == true)
check("atom notes keep both list items",
      bodyInfo?.notes?.contains("检查更新") == true && bodyInfo?.notes?.contains("主题名") == true)

// A tag that is not a version is not an update. `releases.atom` is ordered by
// ref creation and carries plain tags too, so the archive marker
// `archive/windows-native` (percent-encoded `%2F`) used to lead the feed and got
// announced on macOS as "新版本 archive%2Fwindows-native" — a Windows ref shown
// as a macOS update, with the real release pushed out of view.
check("version from v tag", UpdateChecker.versionFromTag("v0.6.4") == "0.6.4")
check("version from bare tag", UpdateChecker.versionFromTag("1.2") == "1.2")
check("version keeps a prerelease suffix",
      UpdateChecker.versionFromTag("v1.0.0-beta.2") == "1.0.0-beta.2")
check("version accepts a build suffix", UpdateChecker.versionFromTag("1.0.0+7") == "1.0.0+7")
check("branch tag is not a version",
      UpdateChecker.versionFromTag("archive%2Fwindows-native") == nil)
check("decoded branch tag is not a version",
      UpdateChecker.versionFromTag("archive/windows-native") == nil)
check("named tag is not a version", UpdateChecker.versionFromTag("nightly") == nil)
check("calver-style single segment rejected", UpdateChecker.versionFromTag("v7") == nil)
check("empty tag is not a version", UpdateChecker.versionFromTag("v") == nil)

let atomWithBranchTag = """
<feed>
 <entry><id>tag:github.com,2008:Repository/1/archive/windows-native</id>
  <link rel="alternate" href="https://github.com/XINKEJU/Siphon/releases/tag/archive%2Fwindows-native"/>
  <title>archive/windows-native</title>
  <content type="html">&lt;p&gt;归档：老结构分支&lt;/p&gt;</content></entry>
 <entry><link href="https://github.com/XINKEJU/Siphon/releases/tag/v0.6.4"/>
  <title>Siphon 0.6.4</title>
  <content type="html">&lt;p&gt;真正的新版本&lt;/p&gt;</content></entry>
</feed>
"""
let branchFirst = UpdateChecker.parseGitHubAtom(Data(atomWithBranchTag.utf8),
                                               repo: "XINKEJU/Siphon")
check("atom skips a branch tag and finds the version",
      branchFirst?.version == "0.6.4")
check("atom takes the notes of the picked entry, not the first one",
      branchFirst?.notes == "真正的新版本")

let atomOnlyBranchTags = """
<feed>
 <entry><link href="https://github.com/XINKEJU/Siphon/releases/tag/archive%2Fwindows-native"/></entry>
 <entry><link href="https://github.com/XINKEJU/Siphon/releases/tag/archive%2Fmacos-native"/></entry>
</feed>
"""
check("atom with no version tag reports nothing",
      UpdateChecker.parseGitHubAtom(Data(atomOnlyBranchTags.utf8),
                                    repo: "XINKEJU/Siphon") == nil)

// The REST path can answer with the same kind of ref (`releases/latest` is the
// newest non-prerelease *release*, and a tag can win that too), so the JSON
// parser applies the same gate and the caller falls back to Atom.
check("REST ignores a branch tag", UpdateChecker.parseGitHubRelease(Data(
    #"{"tag_name":"archive/windows-native","html_url":"https://github.com/x/y"}"#.utf8)) == nil)

// Release asset list (zero-quota discovery). GitHub prints each asset's
// sha256 in its row; the parser must bind it to the right asset.
let hexA = String(repeating: "a", count: 64)
let hexB = String(repeating: "b", count: 64)
let assetsHTML = """
<li class="Box-row">
  <a href="/XINKEJU/Siphon/releases/download/v0.7.0/checksums.txt">checksums.txt</a>
  <span>sha256:\(hexA)</span>
</li>
<li class="Box-row">
  <a href="/XINKEJU/Siphon/releases/download/v0.7.0/Siphon-0.7.0.zip">Siphon-0.7.0.zip</a>
  <span>sha256:\(hexB.uppercased())</span>
</li>
"""
let assets = UpdateChecker.parseExpandedAssets(assetsHTML, tag: "v0.7.0", repo: "XINKEJU/Siphon")
check("expanded assets finds both rows", assets.count == 2)
check("expanded assets keeps the name", assets.first?.name == "checksums.txt")
check("expanded assets builds an absolute URL",
      assets.first?.url.hasPrefix("https://github.com/XINKEJU/Siphon/releases/download/v0.7.0/") == true)
check("expanded assets binds the digest to its own row", assets.first?.sha256 == hexA)
check("expanded assets lowercases the digest", assets.last?.sha256 == hexB)
check("preferred asset skips checksums.txt",
      UpdateChecker.preferredAsset(assets)?.name == "Siphon-0.7.0.zip")
check("preferred asset falls back to dmg", UpdateChecker.preferredAsset([
    UpdateChecker.ReleaseAsset(name: "Siphon-0.7.0.dmg",
                               url: "https://github.com/x/y/Siphon-0.7.0.dmg"),
])?.name == "Siphon-0.7.0.dmg")
check("preferred asset ignores unrelated files", UpdateChecker.preferredAsset([
    UpdateChecker.ReleaseAsset(name: "notes.md", url: "https://github.com/x/y/notes.md"),
]) == nil)
// A release that ships one package per platform must resolve to the macOS one.
check("preferred asset skips a Windows zip",
      UpdateChecker.preferredAsset([
        UpdateChecker.ReleaseAsset(name: "Siphon-0.7.0-windows-x64.zip",
                                   url: "https://github.com/x/y/win.zip"),
        UpdateChecker.ReleaseAsset(name: "Siphon-0.7.0.zip",
                                   url: "https://github.com/x/y/mac.zip"),
      ])?.name == "Siphon-0.7.0.zip")
check("foreign platform packages are rejected",
      UpdateChecker.preferredAsset([
        UpdateChecker.ReleaseAsset(name: "Siphon-Setup.exe", url: "https://github.com/x/y/a.exe"),
        UpdateChecker.ReleaseAsset(name: "siphon-linux.tar.gz", url: "https://github.com/x/y/b"),
      ]) == nil)
check("expanded assets url is https only",
      UpdateChecker.expandedAssetsURL(tag: "v0.7.0", repo: "XINKEJU/Siphon")?.absoluteString
        == "https://github.com/XINKEJU/Siphon/releases/expanded_assets/v0.7.0")

print("PASS: \(pass)  FAIL: \(fail)")
exit(fail == 0 ? 0 : 1)
