# GitHub / HuggingFace 镜像竞速默认关闭

## 背景

GitHub Release 与 HuggingFace 大文件在部分网络下直连缓慢。Ghost 内置可编辑镜像清单并以 `staggered_race` 选路；Siphon 已有通用 `MirrorSupport` 但无内置加速源。

## Considered Options

- **硬编码固定第三方镜像为默认**：镜像由第三方运营，可能失效或篡改内容，且用户无从知晓流量经过谁。
- **每次请求都并发打全部镜像**：浪费带宽并对公共镜像造成压力。
- **默认关闭 + 频闪竞速 + 总长一致才参选**：`GitHubAccelerator` 以 400ms 错峰发 Range 探测，仅响应总长与源站一致者参选；胜出缓存 10 分钟，全败回落原站；设置页可编辑清单。

## Consequences

- 用户主动开启才改动出站目标，默认行为与 MDM 完全一致。
- 与 E22 站点证书、G6 站点指纹快照同属「配置快照 + 装饰器」模式，设置变更即时生效。
