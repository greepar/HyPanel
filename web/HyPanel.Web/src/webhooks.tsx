import { useEffect, useState } from "preact/hooks";
import { Minus, Plus } from "lucide-preact";
import type { ApiClient } from "./api";
import type { Webhook, WebhookDelivery, WebhookEvent, WebhookList } from "./domain";
import { useAutoRefresh, readCache, writeCache } from "./hooks";
import { Empty, ErrorState, formatRelative, Loading, messageFor, Modal, Page } from "./ui";

type Props = { api: ApiClient; setError: (value: string) => void };

/** A header row; a saved one shows an empty value that keeps the stored secret unless retyped. */
type HeaderRow = { name: string; value: string; saved: boolean };
type Draft = { webhook: Webhook | null; name: string; url: string; template: string; all: boolean; events: string[]; enabled: boolean; headers: HeaderRow[] };
const REDACTED = "[REDACTED]";

const draftFor = (webhook: Webhook | null, list: WebhookList): Draft => ({
  webhook,
  name: webhook?.name ?? "",
  url: "",
  template: webhook?.bodyTemplate ?? list.defaultTemplate,
  all: !webhook?.events,
  events: webhook?.events ?? list.events.map((item) => item.type),
  enabled: webhook?.enabled ?? true,
  headers: (webhook?.headers ?? []).map((header) => ({ name: header.name, value: "", saved: true })),
});

/** "https://api.example.com/…" → "api.example.com". */
const host = (preview: string) => preview.replace(/^[a-z]+:\/\//, "").replace(/\/….*$/, "");

const deliveryText = (delivery: WebhookDelivery) =>
  delivery.success
    ? `发送成功${delivery.statusCode ? `（HTTP ${delivery.statusCode}）` : ""}`
    : `发送失败${delivery.attempt > 1 ? `（第 ${delivery.attempt} 次）` : ""}：${delivery.error ?? "未知原因"}`;

/** Webhooks the panel posts notification events to: a URL and a body template with {{placeholders}}. */
export function WebhooksPage({ api, setError }: Props) {
  const [list, setList] = useState<WebhookList | null>(() => readCache<WebhookList>("webhooks:list") ?? null);
  const [loadError, setLoadError] = useState("");
  const [draft, setDraft] = useState<Draft | null>(null);
  const [busy, setBusy] = useState(false);
  const [testing, setTesting] = useState<string | null>(null);
  const [showAll, setShowAll] = useState(false);
  const load = async () => {
    try {
      const next = await api.webhooks();
      setList(next);
      writeCache("webhooks:list", next);
      setLoadError("");
    } catch (reason) {
      setLoadError(messageFor(reason, "无法加载 Webhook"));
    }
  };
  useEffect(() => { void load(); }, []);
  useAutoRefresh(() => load());

  const events: WebhookEvent[] = list?.events ?? [];
  const groups = [...new Set(events.map((item) => item.group))];
  const nameOf = (id: string) => list?.webhooks.find((item) => item.id === id)?.name ?? "已删除";

  const save = async (event: Event) => {
    event.preventDefault();
    if (!draft) return;
    setBusy(true);
    try {
      const body = {
        name: draft.name,
        url: draft.url.trim() || null,
        bodyTemplate: draft.template,
        events: draft.all ? null : draft.events,
        enabled: draft.enabled,
        headers: draft.headers
          .filter((row) => row.name.trim() || row.value.trim())
          .map((row) => ({ name: row.name, value: row.saved && !row.value ? REDACTED : row.value })),
      };
      if (draft.webhook) await api.updateWebhook(draft.webhook.id, body);
      else await api.createWebhook(body);
      setDraft(null);
      setError(draft.webhook ? "Webhook 已保存。" : "Webhook 已添加，可以点“发送测试”确认能收到。");
      await load();
    } catch (reason) {
      setError(messageFor(reason, "无法保存 Webhook"));
    } finally {
      setBusy(false);
    }
  };
  const remove = async (webhook: Webhook) => {
    if (!confirm(`删除 Webhook“${webhook.name}”？`)) return;
    try {
      await api.deleteWebhook(webhook.id);
      await load();
    } catch (reason) {
      setError(messageFor(reason, "无法删除 Webhook"));
    }
  };
  const test = async (webhook: Webhook) => {
    setTesting(webhook.id);
    try {
      const result = await api.testWebhook(webhook.id);
      setError(result.success ? `测试消息已发送到“${webhook.name}”。` : `“${webhook.name}”${deliveryText(result)}`);
      await load();
    } catch (reason) {
      setError(messageFor(reason, "无法发送测试消息"));
    } finally {
      setTesting(null);
    }
  };
  const toggleEnabled = async (webhook: Webhook, enabled: boolean) => {
    try {
      await api.updateWebhook(webhook.id, { name: webhook.name, url: null, bodyTemplate: webhook.bodyTemplate, events: webhook.events, enabled, headers: webhook.headers });
      await load();
    } catch (reason) {
      setError(messageFor(reason, "无法修改 Webhook"));
    }
  };

  if (!list && loadError) return <Page title="通知"><ErrorState message={loadError} retry={() => void load()} /></Page>;
  return (
    <Page
      title="通知"
      description="节点离线、服务起不来、流量到上限这类事件发生时，面板把一条消息 POST 到这里添加的 Webhook。"
      actions={<button className="button button-primary" type="button" disabled={!list} onClick={() => list && setDraft(draftFor(null, list))}>添加 Webhook</button>}
    >
      {!list ? <Loading /> : (
        <>
          <section className="card hook-list">
            {list.webhooks.length ? list.webhooks.map((webhook) => {
              const last = webhook.lastDelivery;
              return (
                <div className="hook-row" key={webhook.id}>
                  <i className={!webhook.enabled ? "offline-dot" : !last || last.success ? "status-dot" : "danger-dot"} />
                  <span className="hook-main">
                    <strong>{webhook.name}</strong>
                    <small>{host(webhook.urlPreview)} · {webhook.events ? `${webhook.events.length} 种事件` : "全部事件"}{webhook.headers.length ? ` · ${webhook.headers.length} 个请求头` : ""}</small>
                  </span>
                  <span className={`hook-last${last && !last.success ? " failed" : ""}`} title={last?.error ?? undefined}>
                    {!webhook.enabled ? "已停用" : last ? `${last.success ? "发送成功" : "发送失败"} · ${formatRelative(last.attemptedAtUtc)}` : "还没有发送过"}
                  </span>
                  <div className="row-actions">
                    <label className="switch" title={webhook.enabled ? "停用" : "启用"}>
                      <input type="checkbox" checked={webhook.enabled} aria-label={`启用 ${webhook.name}`}
                        onChange={(event) => void toggleEnabled(webhook, event.currentTarget.checked)} />
                      <span />
                    </label>
                    <button className="button button-secondary button-small" type="button" disabled={testing === webhook.id}
                      onClick={() => void test(webhook)}>{testing === webhook.id ? "发送中…" : "测试"}</button>
                    <details className="more-menu">
                      <summary aria-label={`${webhook.name} 更多操作`}>•••</summary>
                      <div>
                        <button type="button" onClick={() => setDraft(draftFor(webhook, list))}>编辑</button>
                        <button type="button" className="danger" onClick={() => void remove(webhook)}>删除</button>
                      </div>
                    </details>
                  </div>
                </div>
              );
            }) : (
              <Empty title="还没有 Webhook" description="填一个地址和请求体，出事时第一时间收到消息。"
                action={<button className="button button-primary" type="button" onClick={() => setDraft(draftFor(null, list))}>添加 Webhook</button>} />
            )}
          </section>
          {list.deliveries.length > 0 && (
            <section className="card table-card">
              <div className="hook-section-title">
                <h2>最近发送</h2>
                <small>失败会在 10 秒、1 分钟、5 分钟后各重试一次</small>
              </div>
              {list.deliveries.slice(0, showAll ? undefined : 10).map((delivery) => (
                <div className="delivery-row" key={delivery.id}>
                  <i className={delivery.success ? "status-dot" : "danger-dot"} />
                  <span className="delivery-main">
                    <span>{delivery.title}<small>{nameOf(delivery.webhookId)}{delivery.attempt > 1 ? ` · 第 ${delivery.attempt} 次` : ""}</small></span>
                    {!delivery.success && <small className="delivery-error">{delivery.error ?? "未知原因"}</small>}
                  </span>
                  <time title={new Date(delivery.attemptedAtUtc).toLocaleString()}>{formatRelative(delivery.attemptedAtUtc)}</time>
                </div>
              ))}
              {list.deliveries.length > 10 && (
                <button className="hook-more" type="button" onClick={() => setShowAll(!showAll)}>
                  {showAll ? "收起" : `显示全部 ${list.deliveries.length} 条`}
                </button>
              )}
            </section>
          )}
        </>
      )}
      {draft && list && (
        <Modal title={draft.webhook ? `编辑 ${draft.webhook.name}` : "添加 Webhook"} close={() => setDraft(null)} wide>
          <form className="modal-form" onSubmit={(event) => void save(event)}>
            <label>
              名称
              <input required maxLength={64} placeholder="例如 运维群" value={draft.name}
                onInput={(event) => setDraft({ ...draft, name: event.currentTarget.value })} />
            </label>
            <label>
              Webhook 地址
              <input type="url" required={!draft.webhook} value={draft.url}
                placeholder={draft.webhook ? `${draft.webhook.urlPreview}（留空保持不变）` : "https://"}
                onInput={(event) => setDraft({ ...draft, url: event.currentTarget.value })} />
            </label>
            <label>
              <span className="label-row">
                请求体
                <button className="link-button" type="button" onClick={() => setDraft({ ...draft, template: list.defaultTemplate })}>恢复默认</button>
              </span>
              <textarea className="template-editor webhook-template" spellcheck={false} required value={draft.template}
                onInput={(event) => setDraft({ ...draft, template: event.currentTarget.value })} />
            </label>
            <p className="field-help">
              以 POST 发送，<code>{"{{message}}"}</code> 会换成通知内容（“【HyPanel】标题”、说明和面板链接，各占一行）。
              模板以 {"{"} 或 [ 开头时按 JSON 发送，内容会自动转义，<code>{"{{message}}"}</code> 写在双引号里即可；否则按纯文本发送。
              例如企业微信、钉钉：<code>{'{"msgtype": "text", "text": {"content": "{{message}}"}}'}</code>
            </p>
            <div className="header-editor">
              <div className="header-editor-title">
                <div>
                  <strong>自定义请求头（可选）</strong>
                  <small>可配置 Authorization、签名或接收端要求的其他请求头。</small>
                </div>
                <button className="button button-secondary button-small" type="button"
                  onClick={() => setDraft({ ...draft, headers: [...draft.headers, { name: "", value: "", saved: false }] })}>
                  <Plus size={14} />添加
                </button>
              </div>
              {draft.headers.map((row, index) => {
                const change = (next: Partial<HeaderRow>) =>
                  setDraft({ ...draft, headers: draft.headers.map((item, at) => at === index ? { ...item, ...next } : item) });
                return (
                  <div className="header-row" key={index}>
                    <input aria-label="请求头名称" placeholder="Authorization" maxLength={64} value={row.name}
                      onInput={(event) => change({ name: event.currentTarget.value, saved: false })} />
                    <input aria-label="请求头的值" placeholder={row.saved ? "已保存，留空保持不变" : "Bearer …"} maxLength={2048} value={row.value}
                      onInput={(event) => change({ value: event.currentTarget.value })} />
                    <button className="button button-secondary header-remove" type="button" aria-label="删除这个请求头"
                      onClick={() => setDraft({ ...draft, headers: draft.headers.filter((_, at) => at !== index) })}>
                      <Minus size={14} />
                    </button>
                  </div>
                );
              })}
            </div>
            <label className="switch">
              <input type="checkbox" checked={draft.all}
                onChange={(event) => setDraft({ ...draft, all: event.currentTarget.checked, events: event.currentTarget.checked ? events.map((item) => item.type) : draft.events })} />
              <span />
              接收全部事件（包括以后新增的）
            </label>
            {!draft.all && (
              <div className="group-services">
                {groups.map((group) => (
                  <fieldset key={group}>
                    <legend>{group}</legend>
                    {events.filter((item) => item.group === group).map((item) => (
                      <label className="grant-option" key={item.type}>
                        <input type="checkbox" checked={draft.events.includes(item.type)}
                          onChange={(event) => setDraft({
                            ...draft,
                            events: event.currentTarget.checked ? [...draft.events, item.type] : draft.events.filter((type) => type !== item.type),
                          })} />
                        <span><strong>{item.label}</strong><small className="mono">{item.type}</small></span>
                      </label>
                    ))}
                  </fieldset>
                ))}
              </div>
            )}
            <label className="switch">
              <input type="checkbox" checked={draft.enabled}
                onChange={(event) => setDraft({ ...draft, enabled: event.currentTarget.checked })} />
              <span />
              启用
            </label>
            <footer>
              <button className="button button-secondary" type="button" onClick={() => setDraft(null)}>取消</button>
              <button className="button button-primary" disabled={busy || (!draft.all && draft.events.length === 0)}>
                {draft.webhook ? "保存" : "添加"}
              </button>
            </footer>
          </form>
        </Modal>
      )}
    </Page>
  );
}
