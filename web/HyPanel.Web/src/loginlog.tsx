import { useEffect, useState } from "preact/hooks";
import type { ApiClient } from "./api";
import type { LoginEvent } from "./domain";
import { formatRelative, messageFor } from "./ui";

const methodLabels: Record<LoginEvent["method"], string> = { Password: "密码", Passkey: "通行密钥", Setup: "安装令牌" };
const resultLabels: Record<LoginEvent["result"], string> = { Success: "成功", Failed: "失败", Locked: "已锁定" };

/** "Chrome · macOS" from a user agent; empty when it says nothing recognisable. */
export const describeAgent = (agent: string | null) => {
  if (!agent) return "";
  const browser = /Edg\//.test(agent) ? "Edge" : /OPR\//.test(agent) ? "Opera" : /Firefox\//.test(agent) ? "Firefox"
    : /Chrome\//.test(agent) ? "Chrome" : /Safari\//.test(agent) ? "Safari" : /^curl\//.test(agent) ? "curl" : "";
  const system = /iPhone/.test(agent) ? "iOS" : /iPad/.test(agent) ? "iPadOS" : /Android/.test(agent) ? "Android"
    : /Windows/.test(agent) ? "Windows" : /Mac OS X|Macintosh/.test(agent) ? "macOS" : /Linux/.test(agent) ? "Linux" : "";
  return [browser, system].filter(Boolean).join(" · ");
};

/** Every sign-in attempt to the panel, newest first, on the settings page. */
export function LoginLogPanel({ api, setError }: { api: ApiClient; setError: (value: string) => void }) {
  const [events, setEvents] = useState<LoginEvent[] | null>(null);
  const [failuresOnly, setFailuresOnly] = useState(false);
  const [limit, setLimit] = useState(20);
  useEffect(() => {
    let current = true;
    api.loginEvents(limit + 1, failuresOnly)
      .then((next) => { if (current) setEvents(next); })
      .catch((reason) => setError(messageFor(reason, "无法加载登录日志")));
    return () => { current = false; };
  }, [failuresOnly, limit]);
  const shown = events?.slice(0, limit) ?? [];
  return (
    <section className="card table-card login-log">
      <div className="hook-section-title">
        <div>
          <h2>登录日志</h2>
          <small>每次登录尝试，包括失败和被锁定的。同一 IP 连续输错 5 次会锁定 15 分钟。</small>
        </div>
        <div className="segmented" role="tablist" aria-label="筛选登录日志">
          <button type="button" role="tab" aria-selected={!failuresOnly} className={failuresOnly ? "" : "active"}
            onClick={() => { setFailuresOnly(false); setLimit(20); }}>全部</button>
          <button type="button" role="tab" aria-selected={failuresOnly} className={failuresOnly ? "active" : ""}
            onClick={() => { setFailuresOnly(true); setLimit(20); }}>只看失败</button>
        </div>
      </div>
      {!events ? <p className="list-empty">正在加载…</p> : !shown.length ? <p className="list-empty">{failuresOnly ? "没有失败的登录。" : "还没有登录记录。"}</p> : shown.map((item) => {
        const agent = describeAgent(item.userAgent);
        return (
          <div className="delivery-row login-row" key={item.id}>
            <i className={item.result === "Success" ? "status-dot" : "danger-dot"} />
            <span className="delivery-main">
              <span>
                {item.username ?? <em className="muted">未知用户</em>}
                <small>{methodLabels[item.method]}{agent ? ` · ${agent}` : ""}</small>
              </span>
            </span>
            <span className={`login-result${item.result === "Success" ? "" : " failed"}`}>{resultLabels[item.result]}</span>
            <code className="login-ip">{item.ipAddress}</code>
            <time title={new Date(item.occurredAtUtc).toLocaleString()}>{formatRelative(item.occurredAtUtc)}</time>
          </div>
        );
      })}
      {events && events.length > limit && (
        <button className="hook-more" type="button" onClick={() => setLimit(limit === 20 ? 100 : 500)}>显示更多</button>
      )}
    </section>
  );
}
