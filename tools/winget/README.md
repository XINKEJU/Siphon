# WinGet 提交包（P6）

Windows 分发走 Winget 需要一个真实的发布产物（MSI + SHA-256 + 稳定的 release URL）。
本目录保存清单模板与提交步骤，**发布 0.6.4 之后的第一个 GitHub Release 时即可一键提交**。

## 文件

- `manifest.template.yaml` — 三段合一的清单模板（Installer / Locale / Version），占位符见下表。

## 占位符

| 占位符 | 含义 | 来源 |
|---|---|---|
| `<VERSION>` | 包版本 | CHANGELOG / 安装包版本号 |
| `<INSTALLER_URL>` | MSI 的 GitHub Release 直链 | release.yml 产出的 asset URL |
| `<SHA256>` | MSI 的 SHA-256 | `certutil -hashfile Siphon-<arch>-<ver>.msi SHA256` |
| `<PRODUCT_CODE>` | MSI ProductCode | `powershell (Get-Item .\Siphon.msi).VersionInfo` 或 Orca 查看 |

## 提交步骤（Release 后执行）

1. 解析占位符生成三个清单文件：
   - `manifests/s/XINKEJU/Siphon/<VERSION>/Siphon.XINKEJU.Siphon.installer.yaml`
   - `…/Siphon.XINKEJU.Siphon.locale.zh-CN.yaml`（可再加 en-US）
   - `…/Siphon.XINKEJU.Siphon.yaml`
2. `winget validate <目录>` 本地校验。
3. fork [microsoft/winget-pkgs](https://github.com/microsoft/winget-pkgs)，按上述路径放入清单，
   向上游提交 PR（标题：`Add: Siphon.XINKEJU.Siphon version <VERSION>`）。
4. 合并后 `winget install Siphon` 即可用；后续版本同流程递增。

## 注意

- 清单里的 `InstallerSha256` 必须与 Release asset 逐字节一致，否则 winget 安装校验失败。
- 首次提交只需新版本目录；不用 SourceForge（决策：单一分发渠道，维护成本更低）。
