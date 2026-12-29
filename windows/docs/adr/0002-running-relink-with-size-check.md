# 运行中 relink：同大小校验后无缝换源

## 背景

签名下载地址过期后需要刷新 URL（E21），旧实现只对 `stopped`/`error` 任务生效，下载中必须先暂停、再改地址、再恢复。Ghost 的 `HttpTask.relink()` 允许运行中换链接而不丢进度。

## Considered Options

- **运行中强制重启下载**：丢进度、重新探测，签名链接恰恰最容易变内容。
- **仅替换 URL 字符串、不校验**：若新地址内容长度不同，已写入的偏移会错位，产出损坏文件。
- **先探测总长，一致才热切换**：`RefreshDownloadAddressAsync` 对 `Downloading`/`Queued` 任务先 `ProbeAsync` 新地址；分段引擎每条新请求经 `urlProvider` 现取址，下一个分段边界即无缝生效；单流引擎走 Pause→Resume 续传。

## Consequences

- 内容长度不一致直接拒绝热切换，保持「不猜」的安全口径。
- 进度、已写字节与侧车状态全部保留，无需重建任务。
- 与 G3 看门狗共享同一套区间释放与请求重试路径。
