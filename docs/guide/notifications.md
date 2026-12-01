# 通知（Webhook）

左侧「通知」页面可以添加 Webhook。节点离线、服务起不来、流量到上限这类事件发生时，面板会把消息推送过去。

## 地址和请求体

每个 Webhook 填两样东西：地址，和请求体。面板以 POST 发送，请求体里的 `{{message}}` 会换成通知内容，例如：

```
【HyPanel】节点离线
节点「搬瓦工」已经 3 分钟没有连上面板，最后在线时间 2026-11-30 11:20（北京时间）。
https://面板地址/#/nodes/…/overview
```

最后一行的链接要在「设置」里填了面板地址才有。

- 请求体以 `{` 或 `[` 开头时按 JSON 发送（`Content-Type: application/json`），内容会自动按 JSON 转义，`{{message}}` 写在双引号里就行。
- 其他请求体按纯文本发送。
- 地址里也可以写 `{{message}}`，内容会做 URL 编码。
- 保存时会检查：只能用 `{{message}}`；JSON 请求体填入内容后必须仍是合法 JSON。

Webhook 地址会加密保存（机器人地址里带着令牌），列表里只显示协议和域名。添加后点「发送测试」确认能收到。

### 常见写法

| 接收方 | 请求体 |
| --- | --- |
| 企业微信、钉钉（关键词设为 `HyPanel`） | `{"msgtype": "text", "text": {"content": "{{message}}"}}` |
| 飞书（关键词设为 `HyPanel`） | `{"msg_type": "text", "content": {"text": "{{message}}"}}` |
| Discord | `{"content": "{{message}}"}` |
| Telegram（地址 `https://api.telegram.org/bot<token>/sendMessage?chat_id=<chat_id>`）、Slack | `{"text": "{{message}}"}`（默认值） |
| ntfy 等收纯文本的服务 | `{{message}}` |

### 自定义请求头

接收端需要鉴权时，在「自定义请求头」里添加，例如 `Authorization: Bearer xxx`，也可以用来覆盖 `Content-Type`。请求头的值和地址一样加密保存，页面上不再显示；编辑时值留空表示保持原值。`Host`、`Content-Length` 等由面板自动设置的请求头不能自定义。

此外，请求头里还带 `X-HyPanel-Event`（事件名）和 `X-HyPanel-Delivery`（事件 ID，重试时不变，可用于去重）。机器人返回 200 但带错误码（`errcode`、`code` 不为 0）也算发送失败。

## 事件

| 事件 | 说明 |
| --- | --- |
| `node.offline` / `node.online` | 节点超过 3 分钟没连上面板 / 重新连上 |
| `node.traffic_limit_reached` / `node.traffic_limit_cleared` | 节点流量达到上限、服务已停止 / 上限解除、服务已恢复（见[节点流量上限](./nodes#流量上限)） |
| `agent.update_failed` | Agent 更新失败 |
| `service.failed` / `service.recovered` | 服务持续 1 分钟起不来 / 恢复运行 |
| `user.traffic_exceeded` | 用户流量用完 |
| `user.expired` | 用户到期 |
| `certificate.expiring` | 证书 14 天内到期 |
| `certificate.issue_failed` | 证书签发或续期失败 |

每个 Webhook 可以接收全部事件（包括以后新增的），也可以只勾选其中几种。同一件事只通知一次，恢复后才会再次通知。面板启动时已经存在的问题不会补发通知。

发送失败（连不上、HTTP 非 2xx、机器人返回错误码）会在 10 秒、1 分钟和 5 分钟后各重试一次。最近 50 次发送记录显示在页面下方。
