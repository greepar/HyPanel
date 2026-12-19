import { useEffect, useRef, useState } from "preact/hooks";
import { ChevronRight, Plus, Trash2, Upload } from "lucide-preact";
import { ApiError, type ApiClient, type InstallPlatform, type ProxyTestStatus, type SubscriptionRules } from "./api";
import { useAutoRefresh, readCache, writeCache, dropCache, setLiveClient } from "./hooks";
import { LiveLogPanel } from "./logs";
import { OwnSubscription } from "./subscription";
import { PasskeyPanel } from "./passkey";
import { UsageBreakdownView, type UsageEntry } from "./usage";
import { BackendMark } from "./logos";
import { WebhooksPage } from "./webhooks";
import { LoginLogPanel } from "./loginlog";
import {
  backendFor,
  supports,
  emptyService,
  exitFrom,
  newRoute,
  formFor,
  parseConfig,
  payloadFor,
  setBackendDefinitions,
} from "./backend";
import type {
  AppRoute,
  BackendDefinition,
  BackendField,
  Backup,
  BackupValidation,
  AcmeChallenge,
  Certificate,
  CertificateKind,
  CertificateRequest,
  HealthSummary,
  GlobalSettings,
  Node,
  NodeIdentity,
  NodeTab,
  PublicEndpoint,
  ServerUpdate,
  Service,
  ServiceForm,
  ServiceRef,
  ExitForm,
  RouteForm,
  Usage,
  User,
  UserForm,
  UserGroup,
  PreviousUsage,
} from "./domain";
import { billedTraffic } from "./domain";
import {
  copyText,
  Empty,
  ErrorState,
  formatBytes,
  formatRelative,
  formatUptime,
  Loading,
  messageFor,
  Meter,
  Modal,
  Notice,
  Page,
  percentOf,
  Select,
  Stat,
  usedBytes,
  countryFlag,
  NodeName,
  PasswordInput,
  TabNav,
} from "./ui";

type PageProps = { api: ApiClient; setError: (value: string) => void };
const emptyUser: UserForm = {
  username: "",
  password: "",
  role: "User",
  enabled: true,
  trafficLimitGb: "",
  trafficResetDay: "",
  expiresAtUtc: "",
  groupId: "",
};
/** 24 random bytes as base64url, the same shape the Server generates for Hysteria2 secrets. */
const randomSecret = () => {
  const bytes = crypto.getRandomValues(new Uint8Array(24));
  return btoa(String.fromCharCode(...bytes)).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
};
/** Placeholder the Server returns in place of stored secrets. */
const REDACTED = "[REDACTED]";
const GIB = 1024 ** 3;
const gbFromBytes = (bytes: number | null) =>
  bytes === null ? "" : String(Math.round((bytes / GIB) * 100) / 100);
/** Request body for creating or updating a user from the editor form. */
const userPayload = (form: UserForm) => ({
  username: form.username,
  password: form.password || null,
  role: form.role,
  enabled: form.enabled,
  trafficLimitBytes: form.trafficLimitGb ? Math.round(Number(form.trafficLimitGb) * GIB) : null,
  trafficResetDay: form.trafficResetDay ? Number(form.trafficResetDay) : null,
  expiresAtUtc: form.expiresAtUtc ? new Date(form.expiresAtUtc).toISOString() : null,
  groupId: form.groupId || null,
});

export function AdminApp({
  route,
  api,
  setError,
  account = false,
}: PageProps & { route: AppRoute; account?: boolean }) {
  useEffect(() => {
    setLiveClient(api);
    // Backend features drive the UI everywhere (user grants, editor sections), not only inside the editor.
    void api.backends().then(setBackendDefinitions, () => undefined);
    return () => setLiveClient(null);
  }, [api]);
  const nodeRoute = route.match(
    /^nodes\/([^/]+)\/(overview|services|network|logs|settings)$/,
  );
  // Keyed by section (a node's tabs share one key) so switching sections replays the entrance, tabs animate on their own.
  const section = nodeRoute ? `node:${nodeRoute[1]}` : route;
  const page = nodeRoute ? (
    <NodeDetailPage
      api={api}
      setError={setError}
      nodeId={decodeURIComponent(nodeRoute[1])}
      tab={nodeRoute[2] as NodeTab}
    />
  ) : route === "nodes" ? (
    <NodesPage api={api} setError={setError} />
  ) : route === "users" ? (
    <UsersPage api={api} setError={setError} />
  ) : route === "rules" ? (
    <RulesPage api={api} setError={setError} />
  ) : route === "certificates" ? (
    <CertificatesPage api={api} setError={setError} />
  ) : route === "webhooks" ? (
    <WebhooksPage api={api} setError={setError} />
  ) : route === "settings" ? (
    <SettingsPage api={api} setError={setError} account={account} />
  ) : (
    <OverviewPage api={api} setError={setError} account={account} />
  );
  return <div key={section} className="route-view">{page}</div>;
}

/** TLS certificates on a page of their own: they are shared by services on every node. */
function CertificatesPage({ api, setError }: PageProps) {
  const [certificates, setCertificates] = useState<Certificate[]>(() => readCache<Certificate[]>("certificates:list") ?? []);
  const [loading, setLoading] = useState(() => !readCache("certificates:list"));
  const load = async () => {
    try {
      const next = await api.certificates();
      setCertificates(next);
      writeCache("certificates:list", next);
    } catch (reason) { setError(messageFor(reason, "无法加载证书")); }
    finally { setLoading(false); }
  };
  useEffect(() => { void load(); }, []);
  useAutoRefresh(() => load());
  return (
    <Page title="证书">
      {loading ? <Loading /> : <CertificatePanel api={api} certificates={certificates} setCertificates={setCertificates} setError={setError} />}
    </Page>
  );
}

function SettingsPage({ api, setError, account }: PageProps & { account: boolean }) {
  const [settings, setSettings] = useState<GlobalSettings | null>(null);
  const [loading, setLoading] = useState(true);
  const load = async (silent = false) => {
    if (!silent) setLoading(true);
    try { setSettings(await api.settings()); }
    catch (reason) { setError(messageFor(reason, "无法加载设置")); }
    finally { if (!silent) setLoading(false); }
  };
  useEffect(() => { void load(); }, []);
  const server = settings?.server;
  // "检查更新" asks GitHub for the latest release; only after a check that finds one does the button offer to update.
  const [checked, setChecked] = useState(false);
  const [checking, setChecking] = useState(false);
  const check = async () => {
    setChecking(true);
    try {
      const next = await api.serverUpdate();
      setSettings((current) => (current ? { ...current, server: next } : current));
      setChecked(true);
      if (!next.updateAvailable) setError(`已是最新版本 ${next.currentVersion}。`);
    } catch (reason) { setError(messageFor(reason, "无法检查更新")); }
    finally { setChecking(false); }
  };
  const update = async () => {
    if (!server?.latestVersion || !confirm(`更新 Server 到 ${server.latestVersion}？服务会短暂重启。`)) return;
    try { const result = await api.updateServer(); setError(`Server ${result.version} 更新已开始，完成后刷新页面。`); }
    catch (reason) { setError(messageFor(reason, "无法更新 Server")); }
  };
  const statusLabels: Record<string, string> = { Idle: "正常", Succeeded: "正常", Downloading: "正在下载", Applying: "正在应用", Failed: "失败" };
  const updating = server?.status === "Downloading" || server?.status === "Applying";
  const save = async () => { if (!settings) return; try { await api.updateSettings(settings); setError("全局设置已保存。"); await load(true); } catch (reason) { setError(messageFor(reason, "无法保存设置")); } };
  if (loading || !server || !settings)
    return <Page title="设置"><Loading /></Page>;
  return (
    <Page title="设置">
      <div className="detail-grid">
        <section className="card panel stack-panel">
          <SectionTitle title="Server 版本" description={server.deploymentMode === "Docker" ? "容器由外部编排更新，HyPanel 不访问 Docker daemon。" : "Bare-metal Server 使用 size、SHA256 和 self-test 校验。"} />
          <dl className="facts-list"><div><dt>当前版本</dt><dd>{server.currentVersion}</dd></div><div><dt>最新版本</dt><dd>{server.latestVersion ?? "暂不可用"}</dd></div><div><dt>部署方式</dt><dd>{server.deploymentMode}</dd></div><div><dt>状态</dt><dd>{statusLabels[server.status] ?? server.status}</dd></div></dl>
          {server.error && <Notice kind="error">{server.error}</Notice>}
          {server.deploymentMode === "Docker" ? <Notice>发现新镜像时运行 <code>docker compose pull &amp;&amp; docker compose up -d</code>。</Notice> : <div className="card-actions">{checked && server.updateAvailable
            ? <button className="button button-primary" type="button" disabled={updating} onClick={() => void update()}>{updating ? "正在更新…" : `立即更新到 ${server.latestVersion}`}</button>
            : <button className="button button-secondary" type="button" disabled={checking || updating} onClick={() => void check()}>{checking ? "正在检查…" : "检查更新"}</button>}</div>}
        </section>
        <section className="card panel stack-panel">
          <SectionTitle title="面板地址" description="节点同步、安装命令和订阅链接都使用这个地址。留空则使用当前浏览器访问的地址。" />
          <div className="modal-form">
            <label>面板地址<input placeholder={settings.currentUrl} value={settings.panelUrl ?? ""} onInput={event => setSettings({ ...settings, panelUrl: event.currentTarget.value || null })} /></label>
            <p className="field-help">更换域名：先让新域名也解析到面板并配好 HTTPS，在这里填入新地址并保存。节点会在下次同步时先验证新地址，验证通过后自动切换；确认节点全部在线后再停用旧域名。已导入的订阅需要用新链接重新导入。</p>
          </div>
          <div className="card-actions"><button className="button button-primary" type="button" onClick={() => void save()}>保存</button></div>
        </section>
        <section className="card panel"><SectionTitle title="自动更新" description="新建节点和服务时的默认策略；已有节点可在节点设置里单独开关。" /><div className="modal-form"><label className="switch"><input type="checkbox" checked={settings.agentUpdateDefaultPolicy === "Auto"} onChange={event => setSettings({ ...settings, agentUpdateDefaultPolicy: event.currentTarget.checked ? "Auto" : "Manual" })} /><span />新节点自动更新 Agent</label><label className="switch"><input type="checkbox" checked={settings.backendUpdateDefaultPolicy === "Auto"} onChange={event => setSettings({ ...settings, backendUpdateDefaultPolicy: event.currentTarget.checked ? "Auto" : "Manual" })} /><span />新服务自动更新代理内核</label><label>GitHub 镜像地址<input placeholder="留空使用 GitHub 官方源" value={settings.githubMirrorBaseUrl ?? ""} onInput={event => setSettings({ ...settings, githubMirrorBaseUrl: event.currentTarget.value || null })} /></label><p className="field-help">面板服务器连不上 GitHub 时填写。只用于下载面板、Agent 和代理内核的安装包，版本检查和校验值仍直连 GitHub。节点都从面板下载，不需要访问 GitHub。</p><button className="button button-primary" type="button" onClick={() => void save()}>保存设置</button></div></section>
         <section className="card panel"><SectionTitle title="Release 与数据" description="受控的官方发布来源" /><dl className="facts-list"><div><dt>Agent Release</dt><dd>{settings.agentReleaseVersion ?? "Unavailable"}</dd></div>{Object.entries(settings.backendReleases).map(([name, version]) => <div key={name}><dt>{name}</dt><dd>{version}</dd></div>)}<div><dt>数据目录</dt><dd>{settings.dataDirectory}</dd></div><div><dt>数据库</dt><dd>{formatBytes(settings.databaseSizeBytes)}</dd></div></dl></section>
          {account && <PasskeyPanel api={api} setError={setError} />}
          <BackupPanel api={api} setError={setError} />
          <LoginLogPanel api={api} setError={setError} />
       </div>
    </Page>
  );
}

/**
 * The routing rules every subscription carries: which kinds of traffic get their own group, the admin's own rules
 * (placed first), and, for advanced use, a fully custom template that replaces both.
 */
function RulesPage({ api, setError }: PageProps) {
  const [rules, setRules] = useState<SubscriptionRules | null>(null);
  const [disabled, setDisabled] = useState<string[]>([]);
  const [custom, setCustom] = useState("");
  const [busy, setBusy] = useState(false);
  const show = (value: SubscriptionRules) => {
    setRules(value);
    setDisabled(value.categories.filter((category) => !category.enabled).map((category) => category.id));
    setCustom(value.customRules.join("\n"));
  };
  const load = async () => {
    try { show(await api.subscriptionRules()); } catch (reason) { setError(messageFor(reason, "无法加载规则")); }
  };
  useEffect(() => { void load(); }, []);
  const savedDisabled = rules?.categories.filter((category) => !category.enabled).map((category) => category.id) ?? [];
  const dirty = !!rules && (custom !== rules.customRules.join("\n")
    || disabled.length !== savedDisabled.length || disabled.some((id) => !savedDisabled.includes(id)));
  const save = async () => {
    setBusy(true);
    try {
      show(await api.saveSubscriptionRules({ disabled, customRules: custom.split("\n") }));
      setError("规则已保存，用户更新订阅后生效。");
    } catch (reason) {
      setError(messageFor(reason, "无法保存规则"));
    } finally {
      setBusy(false);
    }
  };
  const toggle = (id: string, on: boolean) =>
    setDisabled((current) => on ? current.filter((item) => item !== id) : [...current, id]);
  return (
    <Page
      title="规则"
      description="所有用户订阅里的分流规则。节点分组（节点选择、手动切换、自动选择）由面板自动生成。"
      actions={<button className="button button-primary" type="button" disabled={busy || !dirty} onClick={() => void save()}>保存规则</button>}
    >
      {rules?.usingCustomTemplate && (
        <Notice>正在使用下方“高级”里的自定义模板，这里的分类和自定义规则暂不生效。恢复内置规则后才会使用它们。</Notice>
      )}
      {!rules ? <Loading /> : (
        <div className="rules-layout">
          <section className="card panel">
            <SectionTitle title="分类" description="每个分类在客户端里是一个单独的策略组，可以各自选节点。关闭后不再单独成组，这部分流量按其余规则走。" />
            <div className="rule-categories">
              {rules.categories.map((category) => (
                <label className="switch rule-category" key={category.id}>
                  <input type="checkbox" disabled={category.required} checked={category.required || !disabled.includes(category.id)}
                    onChange={(event) => toggle(category.id, event.currentTarget.checked)} />
                  <span />
                  <div>
                    <strong>{category.name}</strong>
                    <small>{category.required ? `${category.description}（必需）` : category.description}</small>
                  </div>
                </label>
              ))}
            </div>
          </section>
          <section className="card panel">
            <SectionTitle title="自定义规则" description="放在所有内置规则之前，先匹配先生效。每行一条，# 开头的行是注释。" />
            <textarea className="template-editor rules-editor" spellcheck={false} value={custom}
              placeholder={"# 例如：\nDOMAIN-SUFFIX,example.com,DIRECT\nDOMAIN-KEYWORD,openai,🤖 ChatGPT\nPROCESS-NAME,rustdesk.exe,DIRECT\nIP-CIDR,10.0.0.0/8,DIRECT,no-resolve"}
              onInput={(event) => setCustom(event.currentTarget.value)} />
            <p className="field-help">
              格式为“类型,内容,策略”，类型如 DOMAIN、DOMAIN-SUFFIX、DOMAIN-KEYWORD、IP-CIDR、PROCESS-NAME。可用的策略：
              {rules.policies.join("、")}。
            </p>
          </section>
          <details className="card panel advanced-template">
            <summary>
              <strong>高级：完全自定义模板</strong>
              <span>自己写整份 Mihomo 配置。保存后上面的分类和自定义规则不再生效。</span>
            </summary>
            <SubscriptionTemplatePanel api={api} setError={setError} changed={() => void load()} />
          </details>
        </div>
      )}
    </Page>
  );
}

/** A fully custom Mihomo template, starting from the built-in one; resetting goes back to the rules above. */
function SubscriptionTemplatePanel({ api, setError, changed }: PageProps & { changed: () => void }) {
  const [value, setValue] = useState<{ template: string; isCustom: boolean; defaultTemplate: string } | null>(null);
  const [draft, setDraft] = useState("");
  const [busy, setBusy] = useState(false);
  useEffect(() => {
    void api.subscriptionTemplate().then((result) => { setValue(result); setDraft(result.template); }, (reason) => setError(messageFor(reason, "无法加载订阅模板")));
  }, []);
  const apply = (result: { template: string; isCustom: boolean; defaultTemplate: string }, message: string) => {
    setValue(result);
    setDraft(result.template);
    setError(message);
  };
  const save = async () => {
    setBusy(true);
    try { apply(await api.saveSubscriptionTemplate(draft), "订阅模板已保存，客户端下次更新订阅即生效。"); changed(); }
    catch (reason) { setError(messageFor(reason, "模板无效，请检查 YAML")); }
    finally { setBusy(false); }
  };
  const reset = async () => {
    if (!confirm("恢复为内置规则？当前自定义模板会丢失。")) return;
    setBusy(true);
    try { apply(await api.resetSubscriptionTemplate(), "已恢复内置规则。"); changed(); }
    catch (reason) { setError(messageFor(reason, "无法恢复默认模板")); }
    finally { setBusy(false); }
  };
  return (
    <div className="template-panel">
      <div className="section-toolbar">
        <div>
          <span>
            {value ? (value.isCustom ? "当前使用：自定义模板" : "当前使用：内置规则。下面是按上面的设置生成的模板，可以在此基础上修改。") : "加载中…"}
          </span>
        </div>
        <div className="row-actions">
          {value?.isCustom && (
            <button className="button button-secondary" type="button" disabled={busy} onClick={() => void reset()}>
              恢复内置规则
            </button>
          )}
          <button className="button button-primary" type="button" disabled={busy || !value || draft === value.template} onClick={() => void save()}>
            保存模板
          </button>
        </div>
      </div>
      <p className="field-help">
        标准 Mihomo YAML。<code>proxies: ~</code> 这一行会被替换成用户可用的节点；策略组里的 <code>- __ALL_PROXIES__</code> 会展开为全部节点名，
        <code>- __DIRECT_PROXIES__</code>、<code>- __DIRECT_V6_PROXIES__</code>、<code>- __RELAY_PROXIES__</code> 分别展开为直连、直连 IPv6 和经代理出去的节点；
        也可以用 Mihomo 自带的 <code>include-all: true</code> + <code>filter: "正则"</code> 按节点名自动归组（节点名格式见文档，例如“🇯🇵 东京 · 搬瓦工 Hy2”“🇺🇸 洛杉矶 · DMIT -&gt; 🇫🇷 WS130”）。
      </p>
      <textarea className="template-editor" spellcheck={false} value={draft} onInput={(event) => setDraft(event.currentTarget.value)} />
    </div>
  );
}

function BackupPanel({ api, setError }: PageProps) {
  const [backups, setBackups] = useState<Backup[]>([]);
  const [validation, setValidation] = useState<BackupValidation | null>(null);
  const [confirmation, setConfirmation] = useState("");
  const [busy, setBusy] = useState(false);
  const fileInput = useRef<HTMLInputElement>(null);
  const load = async () => { try { setBackups(await api.backups()); } catch (reason) { setError(messageFor(reason, "无法加载备份列表")); } };
  useEffect(() => { void load(); }, []);
  const create = async () => {
    setBusy(true);
    try { const backup = await api.createBackup(); setBackups(current => [backup, ...current]); setError("备份已创建。"); }
    catch (reason) { setError(messageFor(reason, "无法创建备份")); }
    finally { setBusy(false); }
  };
  const download = async (backup: Backup) => {
    try { const { blob, filename } = await api.downloadBackup(backup.id); const url = URL.createObjectURL(blob); const link = document.createElement("a"); link.href = url; link.download = filename; link.click(); URL.revokeObjectURL(url); }
    catch (reason) { setError(messageFor(reason, "无法下载备份")); }
  };
  const remove = async (backup: Backup) => {
    if (!confirm("删除此备份？此操作无法撤销。")) return;
    try { await api.deleteBackup(backup.id); setBackups(current => current.filter(item => item.id !== backup.id)); setError("备份已删除。"); }
    catch (reason) { setError(messageFor(reason, "无法删除备份")); }
  };
  const [fileName, setFileName] = useState("");
  const [dragging, setDragging] = useState(false);
  const validate = async (file: File | undefined) => {
    setValidation(null); setConfirmation("");
    if (!file) return;
    setFileName(file.name);
    setBusy(true);
    try { setValidation(await api.validateBackup(file)); }
    catch (reason) { setError(messageFor(reason, "无法验证备份文件")); }
    finally { setBusy(false); if (fileInput.current) fileInput.current.value = ""; }
  };
  const restore = async () => {
    if (!validation?.valid || confirmation !== "RESTORE") return;
    setBusy(true);
    try { const result = await api.restoreBackup(validation.validationId); setError(`恢复已开始：${result.status}。Server 将重启，当前会话可能断开。`); }
    catch (reason) { setError(messageFor(reason, "无法恢复备份")); }
    finally { setBusy(false); }
  };
  return <section className="card panel backup-panel">
    <SectionTitle title="数据备份与恢复" description="创建、下载或验证 Server 数据库备份。" />
    <div className="section-toolbar"><span>最近备份</span><button className="button button-primary" type="button" disabled={busy} onClick={() => void create()}>{busy ? "处理中…" : "立即创建备份"}</button></div>
    {backups.length ? <div className="backup-list">{backups.map(backup => <article className="backup-row" key={backup.id}><div><strong>{formatDate(backup.createdAtUtc)}</strong><small>{formatBytes(backup.sizeBytes)} · Schema {backup.schemaVersion} · Server {backup.serverVersion}</small></div><div className="row-actions"><button className="button button-secondary" type="button" onClick={() => void download(backup)}>下载</button><button className="button button-secondary" type="button" onClick={() => void remove(backup)}>删除</button></div></article>)}</div> : <p className="muted">还没有备份。</p>}
    <div className="backup-restore"><h3>从文件恢复</h3><p className="muted">先选择 .gz 备份文件进行验证。验证通过后才会显示恢复确认。</p><label
        className={`file-drop${dragging ? " dragging" : ""}${busy ? " busy" : ""}`}
        onDragOver={event => { event.preventDefault(); setDragging(true); }}
        onDragLeave={() => setDragging(false)}
        onDrop={event => { event.preventDefault(); setDragging(false); if (!busy) void validate(event.dataTransfer?.files[0]); }}>
        <input ref={fileInput} type="file" accept=".gz,application/gzip" disabled={busy} onChange={event => void validate(event.currentTarget.files?.[0])} />
        <span className="file-drop-icon" aria-hidden="true"><Upload size={18} /></span>
        <span className="file-drop-text">
          <strong>{busy && fileName ? `正在验证 ${fileName}…` : fileName || "选择备份文件"}</strong>
          <small>{fileName && !busy ? "点击可换一个文件" : "点击选择，或把 .gz 文件拖到这里"}</small>
        </span>
      </label>
      {validation && <><dl className="facts-list"><div><dt>备份时间</dt><dd>{validation.createdAtUtc ? formatDate(validation.createdAtUtc) : "不可用"}</dd></div><div><dt>Server 版本</dt><dd>{validation.serverVersion ?? "不可用"}</dd></div><div><dt>Schema 版本</dt><dd>{validation.schemaVersion ?? "不可用"}（格式 {validation.formatVersion ?? "不可用"}）</dd></div><div><dt>数据库大小</dt><dd>{validation.databaseSizeBytes == null ? "不可用" : formatBytes(validation.databaseSizeBytes)}</dd></div><div><dt>完整性检查</dt><dd>{validation.databaseIntegrity ? "通过" : "未通过"}</dd></div><div><dt>MasterKey 兼容</dt><dd>{validation.masterKeyCompatible ? "兼容" : "不兼容"}</dd></div></dl>
        {validation.error && <Notice kind="error">{validation.error}</Notice>}
        {validation.valid && <div className="restore-controls"><Notice>恢复将覆盖当前数据，Server 会重启，当前会话可能断开。请在下方输入 RESTORE 确认。</Notice><label>输入 RESTORE<input value={confirmation} onInput={event => setConfirmation(event.currentTarget.value)} autoComplete="off" /></label><button className="button button-primary" type="button" disabled={busy || confirmation !== "RESTORE"} onClick={() => void restore()}>恢复备份</button></div>}
      </>}
    </div>
  </section>;
}

type CertificateDraft = {
  name: string;
  kind: CertificateKind;
  certificatePath: string;
  privateKeyPath: string;
  domain: string;
  acmeEmail: string;
  acmeChallenge: AcmeChallenge;
  acmeDnsToken: string;
};
const certificateKindLabels: Record<CertificateKind, string> = { Upload: "手动上传", Path: "路径映射（自动同步）", Acme: "ACME 自动续签" };
const acmeChallengeLabels: Record<AcmeChallenge, string> = {
  http: "HTTP 验证（需开放 TCP 80）",
  tls: "TLS-ALPN 验证（需开放 TCP 443）",
  cloudflare: "Cloudflare DNS 验证（无需开放端口）",
};
/** Short description for certificate lists and pickers. */
const certificateSummary = (certificate: Certificate) =>
  certificate.kind === "Upload"
    ? `到期 ${certificate.expiresAtUtc ? formatDate(certificate.expiresAtUtc) : "未知"}`
    : certificate.kind === "Path"
      ? `自动同步 · 到期 ${certificate.expiresAtUtc ? formatDate(certificate.expiresAtUtc) : "未知"}`
      : certificate.acmeStatus === "Issued" && certificate.expiresAtUtc
        ? `ACME · 到期 ${formatDate(certificate.expiresAtUtc)}`
        : "ACME · 尚未签发";

/** The line under an ACME certificate: issued and when it renews, still in progress, or why it failed. */
function acmeState(certificate: Certificate): { text: string; tone: "ok" | "busy" | "error" | "muted" } {
  const renews = (expires: string) => {
    const at = new Date(new Date(expires).getTime() - 30 * 86_400_000);
    return at.getTime() <= Date.now() ? "即将续签" : `${formatDate(at.toISOString())} 起自动续签`;
  };
  switch (certificate.acmeStatus) {
    case "Issuing": return { text: "正在向 Let's Encrypt 申请…", tone: "busy" };
    case "Failed": return { text: `申请失败：${certificate.acmeError ?? "未知原因"}${certificate.acmeAttemptedAtUtc ? `（${formatRelative(certificate.acmeAttemptedAtUtc)}，1 小时后重试）` : ""}`, tone: "error" };
    case "WaitingForService": return { text: "HTTP / TLS 验证需要节点配合：还没有启用的服务使用这张证书。", tone: "muted" };
    case "Issued":
      return certificate.expiresAtUtc
        ? { text: `已签发 · 有效期至 ${formatDate(certificate.expiresAtUtc)} · ${renews(certificate.expiresAtUtc)}`, tone: "ok" }
        : { text: "已签发", tone: "ok" };
    default: return { text: "等待申请", tone: "busy" };
  }
}

function CertificatePanel({ api, certificates, setCertificates, setError }: { api: ApiClient; certificates: Certificate[]; setCertificates: (value: Certificate[]) => void; setError: (value: string) => void }) {
  const empty: CertificateDraft = { name: "", kind: "Upload", certificatePath: "", privateKeyPath: "", domain: "", acmeEmail: "", acmeChallenge: "http", acmeDnsToken: "" };
  const [draft, setDraft] = useState<CertificateDraft>(empty);
  const certificatePem = useRef<HTMLTextAreaElement>(null);
  const privateKeyPem = useRef<HTMLTextAreaElement>(null);
  const [editing, setEditing] = useState<Certificate | null>(null);
  const [busy, setBusy] = useState(false);
  const change = <K extends keyof CertificateDraft>(key: K, value: CertificateDraft[K]) => setDraft(current => ({ ...current, [key]: value }));
  const clear = () => { setDraft(empty); setEditing(null); if (certificatePem.current) certificatePem.current.value = ""; if (privateKeyPem.current) privateKeyPem.current.value = ""; };
  const submit = async (event: Event) => {
    event.preventDefault();
    setBusy(true);
    try {
      const body: CertificateRequest = draft.kind === "Upload"
        ? { name: draft.name, kind: "Upload", certificatePem: certificatePem.current?.value ?? "", privateKeyPem: privateKeyPem.current?.value ?? "" }
        : draft.kind === "Path"
          ? { name: draft.name, kind: "Path", certificatePath: draft.certificatePath, privateKeyPath: draft.privateKeyPath }
          : { name: draft.name, kind: "Acme", domain: draft.domain, acmeEmail: draft.acmeEmail, acmeChallenge: draft.acmeChallenge, acmeDnsToken: draft.acmeDnsToken || undefined };
      const certificate = editing ? await api.replaceCertificate(editing.id, body) : await api.createCertificate(body);
      setCertificates(editing ? certificates.map(item => item.id === certificate.id ? certificate : item) : [...certificates, certificate]);
      clear();
      setError(editing ? "证书已更新，使用它的服务会自动重新部署。" : "证书已添加。");
    } catch (reason) { setError(messageFor(reason, editing ? "无法更新证书，请检查填写内容" : "无法添加证书，请检查填写内容")); }
    finally { setBusy(false); }
  };
  const edit = (certificate: Certificate) => {
    setEditing(certificate);
    setDraft({
      ...empty,
      name: certificate.name,
      kind: certificate.kind,
      certificatePath: certificate.certificatePath ?? "",
      privateKeyPath: certificate.privateKeyPath ?? "",
      domain: certificate.san[0]?.replace(/^DNS[:=]/, "") ?? "",
      acmeEmail: certificate.acmeEmail ?? "",
      acmeChallenge: certificate.acmeChallenge ?? "http",
    });
  };
  const remove = async (certificate: Certificate) => {
    if (!confirm(`删除证书“${certificate.name}”？`)) return;
    try {
      await api.deleteCertificate(certificate.id);
      setCertificates(certificates.filter(item => item.id !== certificate.id));
      if (editing?.id === certificate.id) clear();
      setError("证书已删除。");
    } catch (reason) {
      setError(reason instanceof ApiError && reason.status === 409 ? "证书仍被服务使用，请先在服务中换用其他证书。" : messageFor(reason, "无法删除证书"));
    }
  };
  const detail = (certificate: Certificate) => certificate.kind === "Upload"
    ? `${certificate.san.join(", ") || certificate.subject || "无 SAN"} · 有效期至 ${certificate.expiresAtUtc ? formatDate(certificate.expiresAtUtc) : "未知"}`
    : certificate.kind === "Path"
      ? `${certificate.san.join(", ") || certificate.subject || "无 SAN"} · 有效期至 ${certificate.expiresAtUtc ? formatDate(certificate.expiresAtUtc) : "未知"} · ${certificate.certificatePath}`
      : `${certificate.san.join(", ")} · ${certificate.acmeChallenge ? acmeChallengeLabels[certificate.acmeChallenge] : ""}`;
  const issue = async (certificate: Certificate) => {
    try {
      await api.issueCertificate(certificate.id);
      setCertificates(certificates.map(item => item.id === certificate.id ? { ...item, acmeStatus: "Issuing", acmeError: null } : item));
      setError(`已开始申请“${certificate.name}”，通常需要一分钟左右。`);
    } catch (reason) { setError(messageFor(reason, "无法开始申请")); }
  };
  return <section className="card panel certificate-panel">
    <SectionTitle title="TLS 证书" description="需要证书的服务（Hysteria 2、AnyTLS）使用。可以手动上传、同步面板服务器上的证书文件，或由面板自动向 Let's Encrypt 申请并续签。" />
    {certificates.length ? <div className="certificate-list">{certificates.map(certificate => <article className="certificate-row" key={certificate.id}>
      <div>
        <strong>{certificate.name} <span className="badge">{certificateKindLabels[certificate.kind]}</span></strong>
        <small>{detail(certificate)}</small>
        <small>
          使用中 {certificate.usedBy} 个服务
          {certificate.kind === "Path" && certificate.sourceCheckedAtUtc && ` · 上次检测 ${formatRelative(certificate.sourceCheckedAtUtc)}`}
        </small>
        {certificate.kind === "Path" && certificate.sourceError && <small className="certificate-error">{certificate.sourceError}</small>}
        {certificate.kind === "Acme" && (() => { const state = acmeState(certificate); return <small className={`acme-state acme-${state.tone}`}>{state.tone === "busy" && <i className="pending-dot" />}{state.text}</small>; })()}
      </div>
      <div className="row-actions">
        {certificate.kind === "Acme" && <button className="button button-secondary button-small" type="button" disabled={certificate.acmeStatus === "Issuing"}
          onClick={() => void issue(certificate)}>{certificate.acmeStatus === "Issued" ? "立即续签" : "立即申请"}</button>}
        <button className="button button-secondary button-small" type="button" onClick={() => edit(certificate)}>编辑</button>
        <button className="link-button" type="button" disabled={certificate.usedBy > 0} title={certificate.usedBy > 0 ? "仍被服务使用" : undefined} onClick={() => void remove(certificate)}>删除</button>
      </div>
    </article>)}</div> : <p className="muted">还没有证书。</p>}
    <form className="certificate-form" onSubmit={event => void submit(event)}>
      <div className="section-toolbar">
        <h3>{editing ? `编辑 ${editing.name}` : "添加证书"}</h3>
        <div className="segmented" role="tablist" aria-label="证书来源">
          {(Object.keys(certificateKindLabels) as CertificateKind[]).map(kind => <button key={kind} type="button" role="tab" aria-selected={draft.kind === kind} className={draft.kind === kind ? "active" : ""} onClick={() => change("kind", kind)}>{certificateKindLabels[kind]}</button>)}
        </div>
      </div>
      <label>名称<input required value={draft.name} placeholder="例如 hk-hy2" onInput={event => change("name", event.currentTarget.value)} /></label>
      {draft.kind === "Upload" && <>
        <p className="field-help">粘贴证书和私钥，由面板加密保存并下发到节点。到期前需要手动替换。</p>
        <div className="form-grid">
          <label>证书 PEM<textarea required ref={certificatePem} placeholder="-----BEGIN CERTIFICATE-----" /></label>
          <label>私钥 PEM<textarea required ref={privateKeyPem} placeholder="-----BEGIN PRIVATE KEY-----" /></label>
        </div>
      </>}
      {draft.kind === "Path" && <>
        <p className="field-help">填写<strong>面板服务器</strong>上的证书与私钥文件路径（例如 Lucky、certbot、acme.sh 续签后固定输出的位置）。面板每分钟检测一次，文件里的证书一变就自动下发到所有使用它的节点；新文件无效时继续使用旧证书并在这里提示。面板以 <code>hypanel</code> 用户运行，需要能读取这两个文件，且不能放在 /root 或 /home 下。</p>
        <div className="form-grid">
          <label>证书文件路径<input required placeholder="/etc/ssl/hypanel/fullchain.pem" value={draft.certificatePath} onInput={event => change("certificatePath", event.currentTarget.value)} /></label>
          <label>私钥文件路径<input required placeholder="/etc/ssl/hypanel/privkey.pem" value={draft.privateKeyPath} onInput={event => change("privateKeyPath", event.currentTarget.value)} /></label>
        </div>
      </>}
      {draft.kind === "Acme" && <>
        <p className="field-help">由面板向 Let's Encrypt 申请，到期前 30 天自动续签，签发后下发给使用它的所有服务。Cloudflare DNS 验证由面板直接完成；HTTP / TLS 验证由使用这张证书的节点配合，域名需解析到其中一台节点。泛域名（如 <code>*.example.com</code>）需要用 Cloudflare DNS 验证。</p>
        <div className="form-grid">
          <label>域名<input required placeholder="hy.example.com 或 *.example.com" value={draft.domain} onInput={event => {
            const domain = event.currentTarget.value;
            change("domain", domain);
            // Let's Encrypt signs wildcards only through DNS, so a wildcard switches the challenge for the admin.
            if (domain.trim().startsWith("*.") && draft.acmeChallenge !== "cloudflare") change("acmeChallenge", "cloudflare");
          }} /></label>
          <label>联系邮箱<input required type="email" placeholder="用于证书到期通知" value={draft.acmeEmail} onInput={event => change("acmeEmail", event.currentTarget.value)} /></label>
          <label>验证方式<Select ariaLabel="验证方式" value={draft.acmeChallenge} onChange={value => change("acmeChallenge", value as AcmeChallenge)}
            options={(Object.keys(acmeChallengeLabels) as AcmeChallenge[]).map(value => ({ value, label: acmeChallengeLabels[value] }))} /></label>
          {draft.acmeChallenge === "cloudflare" && <label>Cloudflare API Token<PasswordInput required={!editing?.hasAcmeDnsToken} placeholder={editing?.hasAcmeDnsToken ? "已保存，留空则保持不变" : "需要 Zone.DNS 编辑权限"} value={draft.acmeDnsToken} onValue={value => change("acmeDnsToken", value)} /></label>}
        </div>
        {draft.acmeChallenge !== "cloudflare" && <p className="field-help">验证时节点的 Agent 临时监听 TCP {draft.acmeChallenge === "http" ? "80" : "443"}，需要能从公网访问且没有被其他程序占用（被占用时会显示是哪个程序）。需要 Agent 0.5.37 或更新版本。</p>}
      </>}
      <div className="row-actions">
        <button className="button button-primary" type="submit" disabled={busy}>{busy ? "提交中…" : editing ? "保存修改" : "添加证书"}</button>
        {editing && <button className="button button-secondary" type="button" onClick={clear}>取消</button>}
      </div>
    </form>
  </section>;
}

function OverviewPage({ api, setError, account }: PageProps & { account: boolean }) {
  const [health, setHealth] = useState<HealthSummary | null>(() => readCache<HealthSummary>("overview:health") ?? null);
  const [nodes, setNodes] = useState<Node[]>(() => readCache<Node[]>("overview:nodes") ?? []);
  const [loading, setLoading] = useState(() => !readCache("overview:health"));
  const [loadError, setLoadError] = useState("");
  const load = async (silent = false) => {
    const cached = !!readCache("overview:health");
    if (!silent && !cached) {
      setLoading(true);
      setLoadError("");
    }
    try {
      const [nextHealth, nextNodes] = await Promise.all([
        api.health(),
        api.nodes(),
      ]);
      setHealth(nextHealth);
      setNodes(nextNodes);
      writeCache("overview:health", nextHealth);
      writeCache("overview:nodes", nextNodes);
    } catch (reason) {
      if (!silent && !cached) setLoadError(messageFor(reason, "无法加载概览"));
    } finally {
      if (!silent && !cached) setLoading(false);
    }
  };
  useEffect(() => {
    void load();
  }, []);
  useAutoRefresh(() => load(true));
  if (!loading && loadError)
    return (
      <Page
        title="概览"
      >
        <ErrorState message={loadError} retry={() => void load()} />
      </Page>
    );
  return (
    <Page
      title="概览"
      actions={
        <button
          className="button button-secondary"
          type="button"
          onClick={() => void load(true)}
        >
          刷新
        </button>
      }
    >
      {loading ? (
        <Loading />
      ) : health ? (
        <>
          <div className="stats-grid four">
            <Stat
              label="在线节点"
              value={`${health.counts.nodesOnline} / ${health.counts.nodesTotal}`}
              note="30 秒内有 Agent 上报"
              tone={health.counts.nodesOnline === health.counts.nodesTotal ? "good" : "warn"}
            />
            <Stat
              label="运行服务"
              value={`${health.counts.servicesRunning} / ${health.counts.servicesTotal}`}
              note="最近观测为运行中"
              tone={health.counts.servicesRunning === health.counts.servicesTotal ? "good" : "warn"}
            />
            <Stat
              label="配置漂移"
              value={String(health.counts.nodesDrifted)}
              note="期望与应用版本不同"
              tone={health.counts.nodesDrifted ? "warn" : undefined}
            />
            <Stat
              label="失败服务"
              value={String(health.counts.servicesFailed)}
              note="需要立即处理"
              tone={health.counts.servicesFailed ? "bad" : undefined}
            />
          </div>
          {account && <OwnSubscription api={api} setError={setError} />}
          <div className="overview-grid">
            <section className="card panel">
              <SectionTitle
                title="健康问题"
                description={`观测于 ${formatDate(health.observedAtUtc)}`}
              />
              {health.issues.length ? (
                <div className="issue-list">
                  {health.issues.map((issue) => (
                    <a
                      className="issue"
                      href={`#/nodes/${issue.nodeId}/${issue.serviceId ? "services" : issue.kind === "offline" ? "settings" : "overview"}`}
                      key={`${issue.kind}-${issue.nodeId}-${issue.serviceId}`}
                    >
                      <span className={issue.kind === "offline" ? "offline-dot" : issue.kind === "revisionDrift" ? "warn-dot" : "danger-dot"} />
                      <div>
                        <strong>
                          {issue.kind === "offline"
                            ? "节点离线"
                            : issue.kind === "revisionDrift"
                              ? "配置尚未收敛"
                              : "服务运行失败"}
                        </strong>
                        <p>
                          {issue.nodeDisplayName}
                          {issue.serviceName ? ` · ${issue.serviceName}` : ""}
                          {issue.errorMessage ? ` — ${issue.errorMessage}` : ""}
                          {issue.kind === "offline" && (() => {
                            const node = nodes.find((item) => item.id === issue.nodeId);
                            return node ? ` · 最后上报 ${formatRelative(node.lastSeenAt)}` : "";
                          })()}
                        </p>
                      </div>
                      <span className="issue-arrow" aria-hidden="true">›</span>
                    </a>
                  ))}
                </div>
              ) : (
                <Empty
                  title="运行状态良好"
                  description="当前没有离线、漂移或失败问题。"
                />
              )}
            </section>
            <section className="card panel">
              <SectionTitle title="节点快照" description="最近 Agent 状态" />
              {nodes.length ? (
                <div className="compact-list">
                  {visibleNodes(nodes, "all", "").map((node) => (
                    <a className="snapshot-row" key={node.id} href={node.agentId ? `#/nodes/${node.id}/overview` : "#/nodes"}>
                      <NodeSummary node={node} />
                      <NodeResources node={node} />
                    </a>
                  ))}
                </div>
              ) : (
                <Empty
                  title="尚无节点"
                  description="前往节点页面创建并安装第一个 Agent。"
                  action={
                    <a className="button button-primary" href="#/nodes">
                      添加节点
                    </a>
                  }
                />
              )}
            </section>
          </div>
        </>
      ) : null}
    </Page>
  );
}

function NodesPage({ api, setError }: PageProps) {
  const [nodes, setNodes] = useState<Node[]>(() => readCache<Node[]>("nodes:list") ?? []);
  const [loading, setLoading] = useState(() => !readCache("nodes:list"));
  const [loadError, setLoadError] = useState("");
  const [showCreate, setShowCreate] = useState(false);
  const [name, setName] = useState("");
  const [install, setInstall] = useState<{
    node: NodeIdentity;
    platform: InstallPlatform;
    command: string;
    /** The node's Agent when the command was issued; a different Agent coming online means the install finished. */
    previousAgentId: string | null;
  } | null>(null);
  const [busy, setBusy] = useState(false);
  const [filter, setFilter] = useState<"all" | "online" | "offline">("all");
  const [query, setQuery] = useState("");
  const [deleting, setDeleting] = useState<Node | null>(null);
  const load = async (silent = false) => {
    const cached = !!readCache("nodes:list");
    if (!silent && !cached) {
      setLoading(true);
      setLoadError("");
    }
    try {
      const next = await api.nodes();
      setNodes(next);
      writeCache("nodes:list", next);
    } catch (reason) {
      if (!silent && !cached) setLoadError(messageFor(reason, "无法加载节点"));
    } finally {
      if (!silent && !cached) setLoading(false);
    }
  };
  useEffect(() => {
    void load();
  }, []);
  useAutoRefresh(() => load(true), [!!install], install ? 3000 : 5000);
  useEffect(() => {
    if (!install) return;
    const node = nodes.find((item) => item.id === install.node.id);
    if (node?.online && node.agentId && node.agentId !== install.previousAgentId) {
      setInstall(null);
      setError(`${node.displayName} 已安装并上线。`);
    }
  }, [nodes, install]);
  const create = async (event: Event) => {
    event.preventDefault();
    setBusy(true);
    try {
      const node = await api.createNode(name);
      setShowCreate(false);
      setName("");
      await load(true);
      await generate(node, "unix");
    } catch (reason) {
      setError(messageFor(reason, "无法创建节点"));
    } finally {
      setBusy(false);
    }
  };
  const generate = async (
    node: NodeIdentity,
    platform: InstallPlatform,
  ) => {
    setBusy(true);
    try {
      const result = await api.installCommand(node.id, platform);
      setInstall({
        node,
        platform,
        command: result.command,
        previousAgentId: nodes.find((item) => item.id === node.id)?.agentId ?? null,
      });
    } catch (reason) {
      setError(reason instanceof ApiError && reason.status === 400
        ? "无法生成安装命令。请使用 HTTPS 访问 Panel，并确认反向代理传递了 X-Forwarded-Proto。"
        : messageFor(reason, "无法生成安装命令"));
    } finally {
      setBusy(false);
    }
  };
  const check = async (node: Node) => {
    if (!node.agentId) return;
    setBusy(true);
    try {
      await api.healthCheck(node.agentId);
      setError("健康检查命令已排队，Agent 将在下次同步时执行。");
    } catch (reason) {
      setError(messageFor(reason, "无法排队健康检查"));
    } finally {
      setBusy(false);
    }
  };
  const updateable = nodes.filter(
    (node) =>
      node.agentUpdateStatus === "Available" ||
      node.agentUpdateStatus === "Failed",
  );
  const updateAll = async () => {
    if (
      !updateable.length ||
      !confirm(
        `${updateable.length} 个节点可更新到 ${updateable[0].latestAgentVersion}，继续吗？`,
      )
    )
      return;
    setBusy(true);
    try {
      const result = await api.updateAgents(updateable.map((node) => node.id));
      setError(
        `已请求更新 ${result.updatedNodes} 个节点到 ${result.version}。`,
      );
      await load(true);
    } catch (reason) {
      setError(messageFor(reason, "无法请求批量更新"));
    } finally {
      setBusy(false);
    }
  };
  /** Asks GitHub for a new Agent release now, then offers the update when this node is behind. */
  const checkUpdate = async (node: Node) => {
    setBusy(true);
    try {
      const result = await api.checkAgentRelease();
      const next = await api.nodes();
      setNodes(next);
      const current = next.find((item) => item.id === node.id) ?? node;
      if (current.agentUpdateStatus === "Available" || current.agentUpdateStatus === "Failed") {
        if (confirm(`${node.displayName} 可更新到 ${current.latestAgentVersion}（当前 ${current.reportedVersion ?? "未知"}），现在更新吗？`))
          await updateOne(current);
      } else if (result.error) {
        setError(`检查更新失败：${result.error}`);
      } else if (current.agentUpdateStatus === "UpToDate" || current.agentUpdateStatus === "Succeeded") {
        setError(`${node.displayName} 已是最新版本 ${current.reportedVersion ?? result.latestVersion ?? ""}。`);
      } else {
        setError(`${node.displayName} 正在更新中。`);
      }
    } catch (reason) {
      setError(messageFor(reason, "无法检查更新"));
    } finally {
      setBusy(false);
    }
  };
  const updateOne = async (node: Node) => {
    setBusy(true);
    try {
      const result = await api.updateAgent(node.id);
      setError(`已请求 ${node.displayName} 更新到 ${result.version}。`);
      await load(true);
    } catch (reason) {
      setError(messageFor(reason, "无法请求 Agent 更新"));
    } finally {
      setBusy(false);
    }
  };
  if (!loading && loadError)
    return (
      <Page
        title="节点"
      >
        <ErrorState message={loadError} retry={() => void load()} />
      </Page>
    );
  return (
    <Page
      title="节点"
      actions={
        <>
          {updateable.length > 0 && (
            <button
              className="button button-secondary"
              type="button"
              disabled={busy}
              onClick={() => void updateAll()}
            >
              更新所有可更新 Agent
            </button>
          )}
          <button
            className="button button-primary"
            type="button"
            onClick={() => setShowCreate(true)}
          >
            添加节点
          </button>
        </>
      }
    >
      {loading ? (
        <Loading />
      ) : nodes.length ? (
        <>
          <div className="list-toolbar">
            <div className="segmented" role="tablist" aria-label="按状态筛选">
              {([
                ["all", `全部 ${nodes.length}`],
                ["online", `在线 ${nodes.filter((node) => node.online).length}`],
                ["offline", `离线 ${nodes.filter((node) => !node.online).length}`],
              ] as const).map(([value, label]) => (
                <button
                  key={value}
                  type="button"
                  role="tab"
                  aria-selected={filter === value}
                  className={filter === value ? "active" : ""}
                  onClick={() => setFilter(value)}
                >
                  {label}
                </button>
              ))}
            </div>
            <input
              className="search-input"
              type="search"
              placeholder="搜索名称、IP 或平台"
              value={query}
              onInput={(event) => setQuery(event.currentTarget.value)}
            />
          </div>
          <section className="node-list">
            <div className="table-header">
              <span>节点</span>
              <span>Agent</span>
              <span>资源</span>
              <span>最后上报</span>
              <span />
            </div>
            {visibleNodes(nodes, filter, query).map((node) => (
              <div
                className={
                  node.agentId
                    ? "table-row node-table-row clickable"
                    : "table-row node-table-row"
                }
                key={node.id}
                role={node.agentId ? "link" : undefined}
                tabIndex={node.agentId ? 0 : undefined}
                onClick={() => {
                  if (node.agentId) location.hash = `/nodes/${node.id}/overview`;
                }}
                onKeyDown={(event) => {
                  if (
                    event.target === event.currentTarget &&
                    node.agentId &&
                    (event.key === "Enter" || event.key === " ")
                  )
                    location.hash = `/nodes/${node.id}/overview`;
                }}
              >
                <NodeSummary node={node} />
                <span className="node-agent">
                  <span>
                    {node.platform ?? "等待安装"}
                    {node.reportedVersion && (
                      <span className="version-tag">v{node.reportedVersion}</span>
                    )}
                  </span>
                  <AgentUpdatePill node={node} />
                </span>
                <NodeResources node={node} />
                <span className="node-seen" title={node.lastSeenAt ? formatDate(node.lastSeenAt) : undefined}>
                  {formatRelative(node.lastSeenAt)}
                  {node.appliedRevision !== node.desiredRevision && node.agentId && (
                    <small>配置 {node.appliedRevision ?? "—"} → {node.desiredRevision}</small>
                  )}
                </span>
                <div
                  className="row-actions"
                  onClick={(event) => event.stopPropagation()}
                  onKeyDown={(event) => event.stopPropagation()}
                >
                  {!node.agentId && (
                    <button
                      className="button button-primary button-small"
                      type="button"
                      onClick={() => void generate(node, "unix")}
                    >
                      安装 Agent
                    </button>
                  )}
                  <details className="more-menu">
                    <summary aria-label={`${node.displayName} 更多操作`}>
                      •••
                    </summary>
                    <div>
                      {node.agentId && (
                        <button
                          type="button"
                          disabled={busy || !node.online}
                          onClick={() => void check(node)}
                        >
                          健康检查
                        </button>
                      )}
                      {node.agentId && node.agentUpdateStatus !== "Available" && node.agentUpdateStatus !== "Failed" && (
                        <button type="button" disabled={busy} onClick={() => void checkUpdate(node)}>
                          检查更新
                        </button>
                      )}
                      {(node.agentUpdateStatus === "Available" ||
                        node.agentUpdateStatus === "Failed") && (
                        <button
                          type="button"
                          disabled={busy}
                          onClick={() => void updateOne(node)}
                        >
                          {node.agentUpdateStatus === "Failed" ? "重试更新" : "更新 Agent"}
                        </button>
                      )}
                      <button
                        type="button"
                        onClick={() => void generate(node, "unix")}
                      >
                        {node.agentId ? "重新安装" : "安装命令"}
                      </button>
                      <button
                        type="button"
                        className="danger"
                        onClick={() => setDeleting(node)}
                      >
                        删除节点
                      </button>
                    </div>
                  </details>
                </div>
              </div>
            ))}
            {!visibleNodes(nodes, filter, query).length && (
              <p className="list-empty">没有匹配的节点。</p>
            )}
          </section>
        </>
      ) : (
        <section className="card">
          <Empty
            title="创建第一个节点"
            description="节点代表一台运行 Agent 的机器；每个节点可以承载多个独立服务。"
            action={
              <button
                className="button button-primary"
                type="button"
                onClick={() => setShowCreate(true)}
              >
                添加节点
              </button>
            }
          />
        </section>
      )}
      {showCreate && (
        <Modal
          title="添加节点"
          description="创建记录后会立即引导安装 Agent。"
          close={() => setShowCreate(false)}
        >
          <form className="modal-form" onSubmit={(event) => void create(event)}>
            <label>
              节点名称
              <input
                autoFocus
                required
                maxLength={128}
                placeholder="例如：伦敦边缘节点"
                value={name}
                onInput={(event) => setName(event.currentTarget.value)}
              />
            </label>
            <footer>
              <button
                className="button button-secondary"
                type="button"
                onClick={() => setShowCreate(false)}
              >
                取消
              </button>
              <button className="button button-primary" disabled={busy}>
                创建并安装
              </button>
            </footer>
          </form>
        </Modal>
      )}
      {deleting && (
        <DeleteNodeModal
          api={api}
          node={deleting}
          close={() => setDeleting(null)}
          deleted={() => {
            setDeleting(null);
            void load(true);
          }}
          setError={setError}
        />
      )}
      {install && (
        <InstallModal
          value={install}
          busy={busy}
          close={() => setInstall(null)}
          change={(platform) => void generate(install.node, platform)}
          setError={setError}
        />
      )}
    </Page>
  );
}

/** Backends whose Agent provider issues a distinct identity per user (mirrors Server BackendCapabilities). */
const isMultiUserBackend = (backendType: string) => supports(backendType, "multiUser");

function visibleNodes(nodes: Node[], filter: "all" | "online" | "offline", query: string) {
  const needle = query.trim().toLowerCase();
  return nodes
    .filter((node) => filter === "all" || (filter === "online") === node.online)
    .filter((node) =>
      !needle ||
      [node.displayName, node.publicIpv4, node.publicIpv6, node.platform, node.reportedVersion]
        .some((value) => value?.toLowerCase().includes(needle)),
    )
    .sort((left, right) => Number(right.online) - Number(left.online) || left.displayName.localeCompare(right.displayName));
}

const uninstallCommands = () => ({
  unix: `curl -fsSL ${location.origin}/install.sh | sh -s -- --uninstall`,
  powershell: `$env:HYPANEL_UNINSTALL='1'; irm ${location.origin}/install.ps1 | iex`,
  docker: "docker rm -f hypanel-agent; docker volume rm hypanel-agent; nft delete table inet hypanel_hop 2>/dev/null",
});

function UninstallCommands({ setError }: { setError: (value: string) => void }) {
  const commands = uninstallCommands();
  const copy = async (value: string) => {
    try {
      await copyText(value);
      setError("卸载命令已复制。");
    } catch (reason) {
      setError(messageFor(reason, "无法复制命令"));
    }
  };
  return (
    <div className="command-list">
      {([["Linux / macOS", commands.unix], ["Windows (管理员 PowerShell)", commands.powershell], ["Docker", commands.docker]] as const).map(([label, command]) => (
        <div key={label}>
          <span>{label}</span>
          <code>{command}</code>
          <button className="button button-secondary button-small" type="button" onClick={() => void copy(command)}>
            复制
          </button>
        </div>
      ))}
    </div>
  );
}

function DeleteNodeModal({
  api,
  node,
  close,
  deleted,
  setError,
}: {
  api: ApiClient;
  node: Node;
  close: () => void;
  deleted: () => void;
  setError: (value: string) => void;
}) {
  const [confirmation, setConfirmation] = useState("");
  const [busy, setBusy] = useState(false);
  const [done, setDone] = useState(false);
  const remove = async (event: Event) => {
    event.preventDefault();
    setBusy(true);
    try {
      await api.deleteNode(node.id);
      setDone(true);
    } catch (reason) {
      setError(messageFor(reason, "无法删除节点"));
    } finally {
      setBusy(false);
    }
  };
  if (done)
    return (
      <Modal title="节点已删除" description={`${node.displayName} 已从 Panel 移除。`} close={deleted}>
        <div className="modal-form">
          <Notice kind="success">
            {node.online
              ? "该 Agent 将在下次同步时自动停止所有代理服务并清除身份。"
              : "该 Agent 当前离线；若它再次上线，会自动停止代理服务并清除身份。"}
          </Notice>
          <p className="muted">如需从机器上彻底移除 Agent、数据和服务账户，请在目标机器以 root / 管理员运行：</p>
          <UninstallCommands setError={setError} />
          <footer>
            <button className="button button-primary" type="button" onClick={deleted}>
              完成
            </button>
          </footer>
        </div>
      </Modal>
    );
  return (
    <Modal title={`删除 ${node.displayName}`} description="此操作不可撤销。" close={close}>
      <form className="modal-form" onSubmit={(event) => void remove(event)}>
        <Notice kind="error">
          将永久删除该节点、其 Agent 身份、所有服务实例，以及用户在这些服务上的授权和流量记录。
        </Notice>
        <label>
          输入节点名称 <b>{node.displayName}</b> 以确认
          <input
            autoFocus
            autoComplete="off"
            value={confirmation}
            onInput={(event) => setConfirmation(event.currentTarget.value)}
          />
        </label>
        <footer>
          <button className="button button-secondary" type="button" onClick={close}>
            取消
          </button>
          <button
            className="button button-danger"
            disabled={busy || confirmation.trim() !== node.displayName}
          >
            {busy ? "正在删除…" : "永久删除"}
          </button>
        </footer>
      </form>
    </Modal>
  );
}

function AgentUpdatePill({ node, detailed = false }: { node: Node; detailed?: boolean }) {
  const status = node.agentUpdateStatus;
  if (!node.agentId || status === "UpToDate" || (status === "Succeeded" && node.reportedVersion === node.latestAgentVersion))
    return null;
  const tone =
    status === "Failed" ? "bad" : status === "Available" ? "info" : status === "Succeeded" ? "good" : "warn";
  const reason = status === "Failed" && node.agentUpdateError ? agentUpdateErrorLabel(node.agentUpdateError) : "";
  return (
    <span className={`pill pill-${tone}`} title={reason || undefined}>
      {status === "Succeeded" ? `可更新至 ${node.latestAgentVersion}` : agentUpdateLabel(node)}
      {reason && detailed && <span className="pill-detail">：{reason}</span>}
    </span>
  );
}

function NodeResources({ node }: { node: Node }) {
  const metrics = node.metrics;
  if (!metrics || !node.online) return <span className="node-resources muted">{node.agentId ? "—" : "未安装"}</span>;
  const memory = percentOf(usedBytes(metrics.memoryTotalBytes, metrics.memoryAvailableBytes), metrics.memoryTotalBytes);
  return (
    <span className="node-resources">
      <span><b>CPU</b><Meter value={metrics.cpuUsagePercent} label="CPU" /><em>{metrics.cpuUsagePercent.toFixed(0)}%</em></span>
      <span><b>内存</b><Meter value={memory} label="内存" /><em>{memory.toFixed(0)}%</em></span>
    </span>
  );
}

type InstallOptions = { nftables: boolean; tuneNetwork: boolean };
const installOptionsKey = "hypanel.installOptions";
const loadInstallOptions = (): InstallOptions => {
  const defaults = { nftables: true, tuneNetwork: true };
  try {
    return { ...defaults, ...JSON.parse(localStorage.getItem(installOptionsKey) ?? "{}") };
  } catch {
    return defaults;
  }
};
/** Passes the host-preparation switches to install.sh as environment variables of the piped shell. */
const withInstallOptions = (command: string, options: InstallOptions) => {
  const env = [
    options.nftables && "HYPANEL_INSTALL_NFT=1",
    !options.tuneNetwork && "HYPANEL_TUNE_NETWORK=0",
  ].filter(Boolean);
  return env.length ? command.replace(/\| bash$/, `| ${env.join(" ")} bash`) : command;
};

function InstallModal({
  value,
  busy,
  close,
  change,
  setError,
}: {
  value: {
    node: NodeIdentity;
    platform: InstallPlatform;
    command: string;
  };
  busy: boolean;
  close: () => void;
  change: (platform: InstallPlatform) => void;
  setError: (value: string) => void;
}) {
  const [options, setOptions] = useState(loadInstallOptions);
  const toggle = (key: keyof InstallOptions, enabled: boolean) => {
    const next = { ...options, [key]: enabled };
    setOptions(next);
    try {
      localStorage.setItem(installOptionsKey, JSON.stringify(next));
    } catch {
      // Remembering the choice is only a convenience.
    }
  };
  const command = value.platform === "unix" ? withInstallOptions(value.command, options) : value.command;
  const copy = async () => {
    try {
      await copyText(command);
      setError("安装命令已复制。它包含 15 分钟有效的一次性令牌，请勿分享。");
    } catch (reason) {
      setError(messageFor(reason, "无法复制命令"));
    }
  };
  return (
    <Modal
      title={`安装 ${value.node.displayName}`}
      description="在目标机器以管理员权限运行。命令含一次性注册凭据。"
      close={close}
    >
      <div className="segmented compact">
        <button
          type="button"
          className={value.platform === "unix" ? "active" : ""}
          onClick={() => change("unix")}
        >
          Linux / macOS
        </button>
        <button
          type="button"
          className={value.platform === "powershell" ? "active" : ""}
          onClick={() => change("powershell")}
        >
          Windows
        </button>
        <button
          type="button"
          className={value.platform === "docker" ? "active" : ""}
          onClick={() => change("docker")}
        >
          Docker
        </button>
      </div>
      {value.platform === "unix" && (
        <div className="modal-form">
          <label className="switch">
            <input type="checkbox" checked={options.nftables} onChange={(event) => toggle("nftables", event.currentTarget.checked)} />
            <span />
            安装网络工具（端口跳跃需要）
          </label>
          <label className="switch">
            <input type="checkbox" checked={options.tuneNetwork} onChange={(event) => toggle("tuneNetwork", event.currentTarget.checked)} />
            <span />
            优化网络参数（BBR、fq、加大 TCP/UDP 缓冲区）
          </label>
          <p className="field-help">仅对 Linux 生效。失败只会提示，不影响 Agent 安装。</p>
        </div>
      )}
      {value.platform === "docker" && (
        <p className="field-help">
          容器使用主机网络，Agent 保存在 hypanel-agent 数据卷里，会照常自动更新。推荐 Linux 主机；macOS（OrbStack）和
          Windows（Docker Desktop，需在设置里开启 host networking）也能运行，端口跳跃改由 Agent 转发（最多 1024 个端口），
          资源监控显示的是 Docker 虚拟机。网络参数优化需在主机上单独处理。
        </p>
      )}
      <pre className="command-box">{busy ? "正在生成…" : command}</pre>
      <Notice>命令只显示在这里；重新生成会签发新的 15 分钟一次性令牌。主机上线后此窗口会自动关闭。</Notice>
      <footer className="modal-actions">
        <button
          className="button button-secondary"
          type="button"
          onClick={close}
        >
          完成
        </button>
        <button
          className="button button-primary"
          type="button"
          disabled={busy}
          onClick={() => void copy()}
        >
          复制命令
        </button>
      </footer>
    </Modal>
  );
}

function NodeDetailPage({
  api,
  setError,
  nodeId,
  tab,
}: PageProps & { nodeId: string; tab: NodeTab }) {
  const [node, setNode] = useState<Node | null>(() => (readCache<Node[]>("nodes:list") ?? []).find((item) => item.id === nodeId) ?? null);
  const [services, setServices] = useState<Service[]>(() => readCache<Service[]>(`node:${nodeId}:services`) ?? []);
  const [loading, setLoading] = useState(() => !readCache<Node[]>("nodes:list"));
  const [loadError, setLoadError] = useState("");
  const load = async (silent = false) => {
    const cached = !!(readCache<Node[]>("nodes:list") || readCache(`node:${nodeId}:services`));
    if (!silent && !cached) {
      setLoading(true);
      setLoadError("");
    }
    try {
      const [nodes, nextServices] = await Promise.all([
        api.nodes(),
        api.services(nodeId),
      ]);
      writeCache("nodes:list", nodes);
      writeCache(`node:${nodeId}:services`, nextServices);
      setNode(nodes.find((item) => item.id === nodeId) ?? null);
      setServices(nextServices);
    } catch (reason) {
      if (!silent && !cached) setLoadError(messageFor(reason, "无法加载节点详情"));
    } finally {
      if (!silent && !cached) setLoading(false);
    }
  };
  useEffect(() => {
    void load();
  }, [nodeId]);
  useAutoRefresh(() => load(true), [nodeId]);
  if (!loading && (loadError || !node))
    return (
      <Page title="节点详情" description="节点可能不存在或暂时无法读取。">
        <ErrorState
          message={loadError || "找不到节点。"}
          retry={() => void load()}
        />
      </Page>
    );
  if (loading || !node)
    return (
      <Page title="节点详情">
        <Loading />
      </Page>
    );
  const tabs: { value: NodeTab; label: string }[] = [
    { value: "overview", label: "概览" },
    { value: "services", label: "服务" },
    { value: "network", label: "网络" },
    { value: "logs", label: "日志" },
    { value: "settings", label: "设置" },
  ];
  const content =
    tab === "services" ? (
      <ServicesPage api={api} setError={setError} node={node} />
    ) : tab === "network" ? (
      <NodeNetwork api={api} services={services} />
    ) : tab === "logs" ? (
      <NodeLogs nodeId={node.id} api={api} services={services} online={node.online} />
    ) : tab === "settings" ? (
      <NodeSettings api={api} node={node} setError={setError} reload={() => void load(true)} />
    ) : (
      <NodeOverview api={api} node={node} services={services} />
    );
  return (
    <Page
      eyebrow={<a className="breadcrumb" href="#/nodes">← 全部节点</a>}
      title={
        <span className="title-with-status">
          <i className={node.online ? "online-dot" : "offline-dot"} />
          <NodeName node={node} />
        </span>
      }
      description={
        <span className="meta-line">
          <span>{node.online ? "在线" : `离线 · ${formatRelative(node.lastSeenAt)}`}</span>
          {node.trafficSuspended && <span className="text-danger">流量已达上限，服务已停止</span>}
          {node.publicIpv4 && <span className="mono">{node.publicIpv4}</span>}
          {node.publicIpv6 && <span className="mono">{node.publicIpv6}</span>}
          <span>{node.platform ?? "未知平台"}</span>
          <span>Agent {node.reportedVersion ?? "未上报"}</span>
          <AgentUpdatePill node={node} />
        </span>
      }
      actions={
        <>
          <button
            className="button button-secondary"
            type="button"
            onClick={() => void load(true)}
          >
            刷新
          </button>
        </>
      }
    >
      <TabNav
        label="节点详情"
        items={tabs.map((item) => ({ ...item, href: `#/nodes/${node.id}/${item.value}` }))}
        active={tab}
      />
      <div key={tab} className="tab-view">{content}</div>
    </Page>
  );
}

function NodeOverview({ api, node, services }: { api: ApiClient; node: Node; services: Service[] }) {
  const metrics = node.metrics;
  const proxyUp = node.trafficUploadBytes ?? 0;
  const proxyDown = node.trafficDownloadBytes ?? 0;
  return (
    <>
      <div className="stats-grid node-stats">
        <Stat
          label="CPU"
          value={metrics ? `${metrics.cpuUsagePercent.toFixed(1)}%` : "无数据"}
          percent={metrics?.cpuUsagePercent ?? null}
          note="Agent 主机采样"
        />
        <Stat
          label="内存"
          value={
            metrics
              ? `${formatBytes(usedBytes(metrics.memoryTotalBytes, metrics.memoryAvailableBytes))} / ${formatBytes(metrics.memoryTotalBytes)}`
              : "无数据"
          }
          percent={metrics ? percentOf(usedBytes(metrics.memoryTotalBytes, metrics.memoryAvailableBytes), metrics.memoryTotalBytes) : null}
          note="已用 / 总量"
        />
        <Stat
          label="磁盘"
          value={
            metrics
              ? `${formatBytes(usedBytes(metrics.diskTotalBytes, metrics.diskAvailableBytes))} / ${formatBytes(metrics.diskTotalBytes)}`
              : "无数据"
          }
          percent={metrics ? percentOf(usedBytes(metrics.diskTotalBytes, metrics.diskAvailableBytes), metrics.diskTotalBytes) : null}
          note="已用 / 总量"
        />
        <Stat
          label="代理流量"
          value={formatBytes(proxyUp + proxyDown)}
          percent={node.trafficLimitBytes ? percentOf(billedTraffic(node), node.trafficLimitBytes) : null}
          tone={node.trafficSuspended ? "bad" : undefined}
          note={node.trafficLimitBytes
            ? `${node.trafficSuspended ? "已达上限，服务已停止" : `按${node.trafficBilling === "Outbound" ? "出站" : "双向"}计 ${formatBytes(billedTraffic(node))} / ${formatBytes(node.trafficLimitBytes)}`} · ${node.trafficResetDay ? `每月 ${node.trafficResetDay} 日重置` : "不重置"}`
            : `↑ ${formatBytes(proxyUp)} · ↓ ${formatBytes(proxyDown)} · ${node.trafficResetDay ? `每月 ${node.trafficResetDay} 日重置` : "不重置"}`}
        />
        <Stat
          label="运行时间"
          value={metrics ? formatUptime(metrics.uptimeSeconds) : "无数据"}
          note={metrics ? formatDate(metrics.observedAt) : "等待上报"}
        />
        <Stat
          label="服务"
          value={String(services.length)}
          note={`${services.filter((service) => service.runtime?.status === 4).length} 个运行中`}
        />
      </div>
      <section className="card panel">
        <SectionTitle title="节点状态" description="Agent 与配置同步信息" />
        <dl className="facts-list">
          <div>
            <dt>Agent 状态</dt>
            <dd>{node.online ? "在线" : "离线"}</dd>
          </div>
          <div>
            <dt>最后上报</dt>
            <dd>{node.lastSeenAt ? formatDate(node.lastSeenAt) : "从未"}</dd>
          </div>
          <div>
            <dt>配置版本</dt>
            <dd>
              {node.appliedRevision === node.desiredRevision
                ? `已收敛 · r${node.desiredRevision}`
                : `${node.appliedRevision ?? "—"} → ${node.desiredRevision}（等待 Agent 应用）`}
            </dd>
          </div>
          <div>
            <dt>公网 IPv4</dt>
            <dd className="mono">{node.publicIpv4 ?? "未知"}</dd>
          </div>
          <div>
            <dt>公网 IPv6</dt>
            <dd className="mono">{node.publicIpv6 ?? "无"}</dd>
          </div>
          <div>
            <dt>自动更新</dt>
            <dd>{node.agentUpdatePolicy === "Auto" ? "开启" : "关闭"}</dd>
          </div>
        </dl>
      </section>
    </>
  );
}

/** Accounted proxy traffic (per-user usage records) for the services on one node. */
function useNodeUsage(api: ApiClient, services: Service[]) {
  const [usage, setUsage] = useState<Usage[] | null>(null);
  const [users, setUsers] = useState<User[]>([]);
  useEffect(() => {
    let active = true;
    void Promise.all([api.usage(), api.users()]).then(
      ([rows, people]) => {
        if (!active) return;
        const ids = new Set(services.map((service) => service.id));
        setUsage(rows.filter((row) => ids.has(row.serviceId)));
        setUsers(people);
      },
      () => active && setUsage([]),
    );
    return () => {
      active = false;
    };
  }, [services.map((service) => service.id).join()]);
  return { usage, users };
}

function NodeNetwork({ api, services }: { api: ApiClient; services: Service[] }) {
  const { usage, users } = useNodeUsage(api, services);
  if (!usage) return <Loading />;
  const sum = (rows: Usage[]) =>
    rows.reduce((total, row) => ({ up: total.up + row.uploadBytes, down: total.down + row.downloadBytes }), { up: 0, down: 0 });
  const total = sum(usage);
  const byService = services
    .map((service) => ({ service, ...sum(usage.filter((row) => row.serviceId === service.id)) }))
    .sort((a, b) => b.up + b.down - (a.up + a.down));
  const byUser = [...new Set(usage.map((row) => row.userId))]
    .map((userId) => ({
      name: users.find((user) => user.id === userId)?.username ?? userId.slice(0, 8),
      ...sum(usage.filter((row) => row.userId === userId)),
    }))
    .sort((a, b) => b.up + b.down - (a.up + a.down));
  return (
    <>
      <div className="stats-grid">
        <Stat label="代理总流量" value={formatBytes(total.up + total.down)} note="经过本节点代理服务的累计流量" />
        <Stat label="上传" value={formatBytes(total.up)} note="用户发往代理" />
        <Stat label="下载" value={formatBytes(total.down)} note="代理返回用户" />
      </div>
      <div className="detail-grid">
        <section className="card panel">
          <SectionTitle title="按服务" description="各代理服务的累计用户流量" />
          {byService.length ? (
            <dl className="facts-list">
              {byService.map((item) => (
                <div key={item.service.id}>
                  <dt>{item.service.name}</dt>
                  <dd>↑ {formatBytes(item.up)} · ↓ {formatBytes(item.down)}</dd>
                </div>
              ))}
            </dl>
          ) : (
            <p className="muted">此节点没有服务。</p>
          )}
        </section>
        <section className="card panel">
          <SectionTitle title="按用户" description="用户在本节点上的累计流量" />
          {byUser.length ? (
            <dl className="facts-list">
              {byUser.map((item) => (
                <div key={item.name}>
                  <dt>{item.name}</dt>
                  <dd>↑ {formatBytes(item.up)} · ↓ {formatBytes(item.down)}</dd>
                </div>
              ))}
            </dl>
          ) : (
            <p className="muted">还没有用户流量记录；用户通过订阅连接后会在这里出现。</p>
          )}
        </section>
      </div>
    </>
  );
}
function NodeLogs({
  api,
  nodeId,
  services,
  online,
}: {
  api: ApiClient;
  nodeId: string;
  services: Service[];
  online: boolean;
}) {
  const [selectedId, setSelectedId] = useState(
    () => services.find((service) => service.runtime?.errorMessage)?.id ?? services[0]?.id ?? "",
  );
  const selected = services.find((service) => service.id === selectedId) ?? services[0];
  if (!selected)
    return (
      <section className="card">
        <Empty title="此节点没有服务" description="添加服务后可以在这里查看运行日志。" />
      </section>
    );
  return (
    <>
      {services.length > 1 && (
        <div className="segmented log-picker" role="tablist" aria-label="选择服务">
          {services.map((service) => (
            <button
              key={service.id}
              type="button"
              role="tab"
              aria-selected={service.id === selected.id}
              className={service.id === selected.id ? "active" : ""}
              onClick={() => setSelectedId(service.id)}
            >
              {service.runtime?.errorMessage && <i className="danger-dot" />} {service.name}
            </button>
          ))}
        </div>
      )}
      <LiveLogPanel key={selected.id} api={api} nodeId={nodeId} service={selected} online={online} />
    </>
  );
}

function NodeSettings({
  api,
  node,
  setError,
  reload,
}: {
  api: ApiClient;
  node: Node;
  setError: (value: string) => void;
  reload: () => void;
}) {
  const [deleting, setDeleting] = useState(false);
  const [name, setName] = useState(node.displayName);
  const [city, setCity] = useState(node.cityOverride ?? "");
  useEffect(() => setName(node.displayName), [node.displayName]);
  useEffect(() => setCity(node.cityOverride ?? ""), [node.cityOverride]);
  const identityChanged = (name.trim() && name.trim() !== node.displayName) || city.trim() !== (node.cityOverride ?? "");
  const [limitGb, setLimitGb] = useState(gbFromBytes(node.trafficLimitBytes ?? null));
  const [billing, setBilling] = useState<"Both" | "Outbound">(node.trafficBilling ?? "Both");
  useEffect(() => setLimitGb(gbFromBytes(node.trafficLimitBytes ?? null)), [node.trafficLimitBytes]);
  useEffect(() => setBilling(node.trafficBilling ?? "Both"), [node.trafficBilling]);
  const limitValid = limitGb.trim() === "" || Number(limitGb) > 0;
  const limitChanged = limitGb.trim() !== gbFromBytes(node.trafficLimitBytes ?? null) || billing !== (node.trafficBilling ?? "Both");
  const saveLimit = async (event: Event) => {
    event.preventDefault();
    if (!limitValid) return;
    const bytes = limitGb.trim() ? Math.round(Number(limitGb) * GIB) : null;
    try {
      await api.setNodeTrafficLimit(node.id, bytes, billing);
      setError(bytes ? `已设置流量上限 ${formatBytes(bytes)}，达到后节点会停止所有服务。` : "已取消节点流量上限。");
      reload();
    } catch (reason) {
      setError(messageFor(reason, "无法保存流量上限"));
    }
  };
  const rename = async (event: Event) => {
    event.preventDefault();
    const value = name.trim();
    if (!value) return;
    try {
      if (value !== node.displayName) await api.renameNode(node.id, value);
      if (city.trim() !== (node.cityOverride ?? "")) await api.setNodeCity(node.id, city.trim() || null);
      setError("已保存，用户更新订阅后生效。");
      reload();
    } catch (reason) {
      setError(messageFor(reason, "无法保存节点名称"));
    }
  };
  const check = async () => {
    if (!node.agentId) return;
    try {
      await api.healthCheck(node.agentId);
      setError("健康检查命令已排队。");
    } catch (reason) {
      setError(messageFor(reason, "无法排队健康检查"));
    }
  };
  const reinstall = async () => {
    try {
      const result = await api.installCommand(node.id, "unix");
      await copyText(result.command);
      setError("重新安装命令已复制。");
    } catch (reason) {
      setError(reason instanceof ApiError && reason.status === 400
        ? "无法生成重新安装命令。请使用 HTTPS 访问 Panel，并确认反向代理传递了 X-Forwarded-Proto。"
        : messageFor(reason, "无法生成重新安装命令"));
    }
  };
  const update = async () => {
    try {
      const result = await api.updateAgent(node.id);
      setError(`已请求更新到 ${result.version}。`);
      reload();
    } catch (reason) {
      setError(messageFor(reason, "无法请求 Agent 更新"));
    }
  };
  const policy = async (enabled: boolean) => {
    try {
      await api.setAgentUpdatePolicy(node.id, enabled ? "Auto" : "Manual");
      setError(`Agent 自动更新已${enabled ? "开启" : "关闭"}。`);
      reload();
    } catch (reason) {
      setError(messageFor(reason, "无法修改自动更新策略"));
    }
  };
  const resetDay = async (value: string) => {
    try {
      await api.setNodeTrafficResetDay(node.id, value ? Number(value) : null);
      setError(value ? `节点流量将在每月 ${value} 日重置。` : "节点流量不再自动重置。");
      reload();
    } catch (reason) {
      setError(messageFor(reason, "无法修改流量重置日"));
    }
  };
  const resetTraffic = async () => {
    if (!confirm(`清零 ${node.displayName} 的代理流量统计？用户的已用流量不受影响。`)) return;
    try {
      await api.resetNodeTraffic(node.id);
      setError("节点流量统计已清零。");
      reload();
    } catch (reason) {
      setError(messageFor(reason, "无法重置节点流量"));
    }
  };
  const canUpdate =
    node.agentUpdateStatus === "Available" ||
    node.agentUpdateStatus === "Failed";
  return (
    <div className="detail-grid">
      <section className="card panel">
        <SectionTitle title="名称" description="订阅里的节点名是“国旗 城市 · 节点名称”，节点名称适合填厂商名，例如“搬瓦工”或“DMIT”。" />
        <form className="modal-form" onSubmit={(event) => void rename(event)}>
          <label>
            节点名称
            <input value={name} maxLength={128} onInput={(event) => setName(event.currentTarget.value)} />
          </label>
          <label>
            城市
            <input value={city} maxLength={32}
              placeholder={node.detectedCity ? `自动识别：${node.detectedCity}` : "未识别到，可手动填写"}
              onInput={(event) => setCity(event.currentTarget.value)} />
          </label>
          <p className="field-help">留空时使用根据节点 IP 自动识别的城市。识别不准或识别不到时在这里填写，例如“上海”。</p>
          <button className="button button-primary" type="submit" disabled={!name.trim() || !identityChanged}>
            保存
          </button>
        </form>
      </section>
      <section className="card panel">
        <SectionTitle
          title="流量统计"
          description={`本期自 ${node.trafficPeriodStart ? formatDate(node.trafficPeriodStart) : "—"} 起：${formatBytes((node.trafficUploadBytes ?? 0) + (node.trafficDownloadBytes ?? 0))}`}
        />
        <div className="section-toolbar">
          <label>
            每月重置
            <Select
              ariaLabel="节点流量重置日"
              value={node.trafficResetDay?.toString() ?? ""}
              options={[
                { value: "", label: "不重置" },
                ...Array.from({ length: 28 }, (_, index) => ({
                  value: String(index + 1),
                  label: `每月 ${index + 1} 日`,
                })),
              ]}
              onChange={(value) => void resetDay(value)}
            />
          </label>
          <button className="button button-secondary" type="button" onClick={() => void resetTraffic()}>
            立即清零
          </button>
        </div>
        <p className="muted small">
          只清零节点页显示的代理流量，用户的已用流量和限额按各自的重置日处理。重置时间为 UTC 0 点（北京时间 8 点）。
        </p>
        <form className="modal-form" onSubmit={(event) => void saveLimit(event)}>
          <label>
            每月流量上限（GB）
            <input inputMode="decimal" value={limitGb} placeholder="不限"
              onInput={(event) => setLimitGb(event.currentTarget.value)} />
          </label>
          <label>
            厂商计费方式
            <Select
              ariaLabel="厂商计费方式"
              value={billing}
              options={[
                { value: "Both", label: "双向计费（代理流量 × 2）" },
                { value: "Outbound", label: "只算出站（代理流量 × 1）" },
              ]}
              onChange={(value) => setBilling(value as "Both" | "Outbound")}
            />
          </label>
          <p className="field-help">
            {node.trafficLimitBytes
              ? `本期已计 ${formatBytes(billedTraffic(node))} / ${formatBytes(node.trafficLimitBytes)}${node.trafficSuspended ? "，已达上限，服务已停止" : ""}。`
              : "留空为不限。"}
            达到上限后节点上的所有服务会停止，订阅里也不再出现这台节点；到重置日、立即清零或调高上限后约 10 秒内自动恢复。
            代理转发的流量在网卡上进出各一次，所以双向计费的厂商要按两倍算。SSH、系统更新等不走代理的流量统计不到，建议比套餐额度少设一些。
          </p>
          <button className="button button-primary" type="submit" disabled={!limitValid || !limitChanged}>
            保存
          </button>
        </form>
      </section>
      <section className="card panel">
        <SectionTitle title="Agent 更新" description={agentUpdateLabel(node)} />
        <dl className="facts-list">
          <div>
            <dt>当前版本</dt>
            <dd>{node.reportedVersion ?? "未上报"}</dd>
          </div>
          <div>
            <dt>最新版本</dt>
            <dd>{node.latestAgentVersion ?? "暂不可用"}</dd>
          </div>
          <div>
            <dt>目标版本</dt>
            <dd>{node.desiredAgentVersion ?? "无"}</dd>
          </div>
        </dl>
        {node.agentUpdateStatus === "Failed" && node.agentUpdateError && (
          <Notice kind="error">
            更新失败：{agentUpdateErrorLabel(node.agentUpdateError)}
            <code className="error-code">{node.agentUpdateError}</code>
          </Notice>
        )}
        <div className="section-toolbar update-controls">
          <label className="switch">
            <input
              type="checkbox"
              checked={node.agentUpdatePolicy === "Auto"}
              onChange={(event) => void policy(event.currentTarget.checked)}
            />
            <span />
            自动更新 Agent
          </label>
          <button
            className="button button-primary"
            type="button"
            disabled={!canUpdate}
            onClick={() => void update()}
          >
            {node.agentUpdateStatus === "Failed"
              ? "重试更新"
              : `更新到 ${node.latestAgentVersion ?? "最新版"}`}
          </button>
        </div>
      </section>
      <section className="card panel">
        <SectionTitle title="Agent 设置" description="低频维护操作" />
        <div className="row-actions">
          <button
            className="button button-secondary"
            type="button"
            disabled={!node.agentId}
            onClick={() => void check()}
          >
            运行健康检查
          </button>
          <button
            className="button button-secondary"
            type="button"
            onClick={() => void reinstall()}
          >
            复制重新安装命令
          </button>
        </div>
        <p className="muted small">
          重新安装会保留节点身份与服务，并修复文件权限与服务定义；Agent 故障或更新失败时优先使用。
        </p>
      </section>
      <section className="card panel danger-zone">
        <SectionTitle
          title="删除节点"
          description="从 Panel 永久移除此节点；在线的 Agent 会自动停止所有代理服务。"
        />
        <UninstallCommands setError={setError} />
        <div className="section-toolbar">
          <span>先在机器上运行卸载命令，或直接删除节点后再卸载均可。</span>
          <button className="button button-danger" type="button" onClick={() => setDeleting(true)}>
            删除节点
          </button>
        </div>
      </section>
      {deleting && (
        <DeleteNodeModal
          api={api}
          node={node}
          close={() => setDeleting(false)}
          deleted={() => {
            location.hash = "/nodes";
          }}
          setError={setError}
        />
      )}
    </div>
  );
}

function ServicesPage({ api, setError, node }: PageProps & { node: Node }) {
  const nodeId = node.id;
  const [services, setServices] = useState<Service[]>([]);
  const [loading, setLoading] = useState(true);
  const [loadError, setLoadError] = useState("");
  const [editor, setEditor] = useState<{ service: Service | null } | null>(
    null,
  );
  // Services touched since the node last caught up: their badge says 下发中 until the Agent applies the revision.
  const [touched, setTouched] = useState<{ ids: Set<string>; revision: number } | null>(null);
  const applyingNode = node.online && node.appliedRevision !== null && node.appliedRevision < node.desiredRevision;
  // The Agent only counts a revision applied when every service runs, so one service that cannot start (a taken
  // port, say) keeps the node "applying" while the others already run their new config. Name that service instead.
  const failing = services.filter((service) => service.enabled && (service.runtime?.status === 6 || service.runtime?.status === 9));
  useEffect(() => {
    if (touched && node.appliedRevision !== null && node.appliedRevision >= touched.revision) setTouched(null);
  }, [node.appliedRevision, touched]);
  const touch = (ids: string[]) =>
    setTouched((current) => ({ ids: new Set([...(current?.ids ?? []), ...ids]), revision: node.desiredRevision + 1 }));
  // Optimistic switch states: while a PUT is in flight (or the Server has not caught up), auto-refresh
  // must not bounce the toggle back to the old value. Entries expire once the Server agrees or after 15s.
  const overrides = useRef(new Map<string, { enabled?: boolean; backendUpdatePolicy?: "Auto" | "Manual"; at: number }>());
  const pruneOverrides = () => {
    const now = Date.now();
    for (const [id, entry] of overrides.current) if (now - entry.at > 15_000) overrides.current.delete(id);
  };
  const applyOverrides = (list: Service[]): Service[] => {
    pruneOverrides();
    if (!overrides.current.size) return list;
    return list.map((service) => {
      const entry = overrides.current.get(service.id);
      if (!entry) return service;
      if (entry.enabled !== undefined && service.enabled !== entry.enabled)
        return { ...service, enabled: entry.enabled };
      if (entry.backendUpdatePolicy !== undefined && service.backendUpdatePolicy !== entry.backendUpdatePolicy)
        return { ...service, backendUpdatePolicy: entry.backendUpdatePolicy };
      return service;
    });
  };
  const override = (serviceId: string, patch: { enabled?: boolean; backendUpdatePolicy?: "Auto" | "Manual" }) => {
    overrides.current.set(serviceId, { ...patch, at: Date.now() });
  };
  const clearOverride = (serviceId: string) => {
    overrides.current.delete(serviceId);
  };
  const loadServices = async (id: string, signal?: AbortSignal, silent = false) => {
    if (!silent) {
      setLoading(true);
      setLoadError("");
    }
    try {
      const next = await api.services(id, signal);
      if (signal?.aborted) return;
      setServices(
        applyOverrides(
          node.online
            ? next
            : next.map((service) => ({ ...service, runtime: null })),
        ),
      );
    } catch (reason) {
      if (!silent && !(reason instanceof DOMException && reason.name === "AbortError"))
        setLoadError(messageFor(reason, "无法加载服务"));
    } finally {
      if (!silent && !signal?.aborted) setLoading(false);
    }
  };
  useEffect(() => {
    const controller = new AbortController();
    setServices([]);
    void loadServices(nodeId, controller.signal);
    return () => controller.abort();
  }, [nodeId]);
  useAutoRefresh(() => loadServices(nodeId, undefined, true), [nodeId, node.online]);
  const save = async (form: ServiceForm, service: Service | null, address: PublicEndpoint | null, ipv6Entry: boolean) => {
    const payload = payloadFor(form, backendFor(form.backendType));
    const path = `/api/admin/v1/nodes/${nodeId}/services${service ? `/${service.id}` : ""}`;
    const body = service
      ? {
          name: payload.name,
          backendVersion: payload.backendVersion,
          enabled: service.enabled,
          configSchemaVersion: 1,
          configJson: payload.configJson,
          backendType: payload.backendType,
        }
      : payload;
    const result = await api.request<{ id: string } | undefined>(path, {
      method: service ? "PUT" : "POST",
      body: JSON.stringify(body),
    });
    const serviceId = service?.id ?? result?.id;
    if (serviceId) {
      const endpointPath = `/api/admin/v1/nodes/${nodeId}/services/${serviceId}/public-endpoint`;
      await api.request(endpointPath, address
        ? { method: "PUT", body: JSON.stringify(address) }
        : { method: "DELETE" });
      if (ipv6Entry !== (service?.ipv6Entry ?? true))
        await api.request(`/api/admin/v1/nodes/${nodeId}/services/${serviceId}/ipv6-entry`, {
          method: "PUT",
          body: JSON.stringify({ enabled: ipv6Entry }),
        });
    }
    setEditor(null);
    if (serviceId) touch([serviceId]);
    setError(node.online ? `已保存“${payload.name}”，正在下发到节点…` : `已保存“${payload.name}”，节点上线后生效。`);
    await loadServices(nodeId, undefined, true);
  };
  const remove = async (service: Service) => {
    if (!confirm(`确定删除“${service.name}”？Agent 将停止并清理此实例。`))
      return;
    try {
      await api.request(
        `/api/admin/v1/nodes/${nodeId}/services/${service.id}`,
        { method: "DELETE" },
      );
      await loadServices(nodeId, undefined, true);
    } catch (reason) {
      setError(messageFor(reason, "无法删除服务"));
    }
  };
  const enabled = async (service: Service, value: boolean) => {
    // Optimistic: flip the switch immediately and keep it flipped against background refreshes.
    override(service.id, { enabled: value });
    touch([service.id]);
    setServices((current) => current.map((item) => (item.id === service.id ? { ...item, enabled: value } : item)));
    try {
      await api.request(
        `/api/admin/v1/nodes/${nodeId}/services/${service.id}/enabled`,
        { method: "PUT", body: JSON.stringify({ enabled: value }) },
      );
      await loadServices(nodeId, undefined, true);
    } catch (reason) {
      clearOverride(service.id);
      setServices((current) => current.map((item) => (item.id === service.id ? { ...item, enabled: !value } : item)));
      setError(messageFor(reason, "无法更新服务状态"));
    }
  };
  if (!loading && loadError)
    return (
      <ErrorState message={loadError} retry={() => void loadServices(nodeId)} />
    );
  return (
    <section className="node-services">
      <div className="section-toolbar">
        <div>
          <strong>{services.length} 个服务实例</strong>
          {node.trafficSuspended ? (
            <span className="live-status live-status-error" role="status">
              本期流量已达上限，节点上的服务已全部停止。到重置日、清零流量或调高上限后会自动恢复。
            </span>
          ) : applyingNode && failing.length > 0 ? (
            <span className="live-status live-status-error" role="status">
              {failing.map((service) => `“${service.name}”`).join("、")} 没能启动，其他服务已按新配置运行。按下方的错误说明修改后再保存。
            </span>
          ) : applyingNode ? (
            <span className="live-status" role="status"><i className="pending-dot" />正在下发配置到节点，完成后状态会自动更新</span>
          ) : (
            <span>服务只在当前节点范围内管理。</span>
          )}
        </div>
        <button
          className="button button-primary"
          type="button"
          onClick={() => setEditor({ service: null })}
        >
          添加服务
        </button>
      </div>
      {loading ? (
        <Loading />
      ) : services.length ? (
        <section className="card panel">
          <SectionTitle
            title={`${countryFlag(node.countryCode)} ${node.displayName}`.trim()}
            description={`${services.length} 个独立服务实例`}
          />
          <div className="service-list">
            {services.map((service) => (
              <ServiceCard
                key={service.id}
                service={service}
                edit={() => setEditor({ service })}
                remove={() => void remove(service)}
                enabled={(value) => void enabled(service, value)}
                applying={applyingNode && !!touched?.ids.has(service.id) && !failing.includes(service)}
              />
            ))}
          </div>
        </section>
      ) : (
        <section className="card">
          <Empty
            title="这个节点还没有服务"
            description="添加 Hysteria 2、REALITY、AnyTLS 或 SS2022 实例。"
            action={
              <button
                className="button button-primary"
                type="button"
                onClick={() =>
                  setEditor({ service: null })
                }
              >
                添加服务
              </button>
            }
          />
        </section>
      )}
      {editor && (
        <ServiceEditor
          service={editor.service}
          nodeId={nodeId}
          nodeName={node.displayName}
          existingNames={services.map((item) => item.name)}
          publicIpv4={node.publicIpv4 ?? null}
          publicIpv6={node.publicIpv6 ?? null}
          api={api}
          save={save}
          close={() => setEditor(null)}
          setError={setError}
          refresh={() => loadServices(nodeId, undefined, true)}
          onPolicyChange={(serviceId, policy) => {
            override(serviceId, { backendUpdatePolicy: policy });
            setServices((current) => current.map((item) => (item.id === serviceId ? { ...item, backendUpdatePolicy: policy } : item)));
          }}
        />
      )}
    </section>
  );
}

function ServiceCard({
  service,
  edit,
  remove,
  enabled,
  applying,
}: {
  service: Service;
  applying: boolean;
  edit: () => void;
  remove: () => void;
  enabled: (value: boolean) => void;
}) {
  const backend = backendFor(service.backendType);
  const status = service.runtime?.status ?? 0;
  const config = parseConfig(service.configJson);
  const defaultExit = exitFrom(config);
  const routes = Array.isArray(config.routes)
    ? (config.routes as Record<string, unknown>[]).map((item) => ({ id: String(item.id), name: String(item.name ?? ""), exit: exitFrom(item) }))
    : [];
  const version = service.runtime?.backendVersion ?? service.backendVersion;
  const updatable = !!service.latestBackendVersion && service.latestBackendVersion !== version;
  return (
    <article className={`service-card ${applying ? "applying" : ""}`}>
      <div className="service-card-main">
        <BackendMark badge={backend.badge} />
        <div className="service-identity">
          <div>
            <h3>{service.name}</h3>
            {applying ? (
              <span className="badge badge-applying" key="applying"><i className="pending-dot" />下发中</span>
            ) : (
              <StatusBadge status={status} enabled={service.enabled} />
            )}
          </div>
          <p>
            {backendLabel(service.backendType)} <span className="mono">v{version}</span>
            {updatable && <button className="update-hint" type="button" onClick={edit}>可更新到 {service.latestBackendVersion}</button>}
          </p>
        </div>
        <div className="row-actions">
          <button className="button button-secondary" type="button" onClick={edit}>编辑</button>
          <button className="more-button" type="button" title="删除服务" onClick={remove}>删除</button>
          <label className="switch" title={service.enabled ? "已启用" : "已停用"}>
            {/* The label text goes on the input: every span directly inside .switch is drawn as the track. */}
            <input type="checkbox" checked={service.enabled} aria-label={`${service.enabled ? "停用" : "启用"} ${service.name}`}
              onChange={(event) => enabled(event.currentTarget.checked)} />
            <span />
          </label>
        </div>
      </div>
      {routes.length > 0 && (
        <div className="route-strip" aria-label="线路">
          <span className="route-chip"><b>{service.name}</b>{exitLabel(defaultExit)}</span>
          {routes.map((route) => (
            <span className="route-chip" key={route.id}><b>{route.name}</b>{exitLabel(route.exit)}</span>
          ))}
        </div>
      )}
      {service.runtime?.errorMessage && (
        <div className="service-error">
          <strong>{service.runtime.errorCode === "port_in_use" ? "端口被占用" : "运行错误"}</strong>
          <span>
            {service.runtime.errorMessage}
            {service.runtime.status === 9 && "。节点会自动重试，改好配置保存后立即生效。"}
          </span>
        </div>
      )}
    </article>
  );
}

/** The engine as one short line: the official Hysteria server reads "Hysteria 2 Official", others use their name. */
const backendLabel = (backendType: string) =>
  backendType === "hysteria2" ? "Hysteria 2 Official" : backendFor(backendType).name;

/** Backend version, one-click update and the auto-update policy; lives in the editor so the card stays short. */
function BackendUpdates({
  api,
  nodeId,
  service,
  refresh,
  onPolicyChange,
  setError,
}: {
  api: ApiClient;
  nodeId: string;
  service: Service;
  refresh: () => Promise<void>;
  onPolicyChange: (serviceId: string, policy: "Auto" | "Manual") => void;
  setError: (value: string) => void;
}) {
  const [updating, setUpdating] = useState(false);
  // The editor holds a snapshot of the service, so the switch keeps its own state.
  const [auto, setAuto] = useState(service.backendUpdatePolicy === "Auto");
  const current = service.runtime?.backendVersion ?? "未知";
  const latest = service.latestBackendVersion;
  const update = async () => {
    if (!latest || !confirm(`将“${service.name}”更新到 ${latest}？仅此服务会重启，失败时自动回滚。`)) return;
    setUpdating(true);
    try {
      const result = await api.updateBackend(nodeId, service.id);
      setError(`已请求更新 ${service.name} 到 ${result.version}。`);
      await refresh();
    } catch (reason) {
      setError(messageFor(reason, "无法请求后端更新"));
    } finally {
      setUpdating(false);
    }
  };
  const policy = async (enabled: boolean) => {
    const previous = service.backendUpdatePolicy;
    setAuto(enabled);
    onPolicyChange(service.id, enabled ? "Auto" : "Manual");
    try {
      await api.setBackendUpdatePolicy(nodeId, service.id, enabled ? "Auto" : "Manual");
      setError(`后端自动更新已${enabled ? "开启" : "关闭"}。`);
      await refresh();
    } catch (reason) {
      setAuto(previous === "Auto");
      onPolicyChange(service.id, previous);
      setError(messageFor(reason, "无法修改后端更新策略"));
    }
  };
  return (
    <section className="editor-section">
      <header className="editor-section-head">
        <h3>后端</h3>
        <p className="mono">当前 {current} · 目标 {service.backendVersion} · 最新 {latest ?? "未知"}</p>
      </header>
      <div className="backend-updates">
        <button
          className="button button-secondary"
          type="button"
          disabled={updating || !latest || service.backendVersion === latest}
          onClick={() => void update()}
        >
          {updating ? "准备更新…" : latest && service.backendVersion !== latest ? `更新到 ${latest}` : "已是最新"}
        </button>
        <label className="switch">
          <input type="checkbox" checked={auto} onChange={(event) => void policy(event.currentTarget.checked)} />
          <span />自动更新后端
        </label>
      </div>
    </section>
  );
}

function ServiceEditor({
  service,
  nodeId,
  nodeName,
  existingNames,
  publicIpv4,
  publicIpv6,
  api,
  save,
  close,
  setError,
  refresh,
  onPolicyChange,
}: {
  service: Service | null;
  nodeId: string;
  nodeName: string;
  existingNames: string[];
  publicIpv4: string | null;
  publicIpv6: string | null;
  api: ApiClient;
  save: (form: ServiceForm, service: Service | null, address: PublicEndpoint | null, ipv6Entry: boolean) => Promise<void>;
  close: () => void;
  setError: (value: string) => void;
  refresh: () => Promise<void>;
  onPolicyChange: (serviceId: string, policy: "Auto" | "Manual") => void;
}) {
  // A custom subscription address set by an earlier version is kept as is; the editor no longer edits it.
  const [address, setAddress] = useState({ host: "", port: "", sni: "" });
  const [ipv6Entry, setIpv6Entry] = useState(service?.ipv6Entry ?? true);
  useEffect(() => {
    if (!service) return;
    void api.endpoint(nodeId, service.id).then(
      (value) => value && setAddress({ host: value.host, port: String(value.port), sni: value.tlsServerName ?? "" }),
      () => undefined,
    );
  }, [service?.id]);
  const [definitions, setDefinitions] = useState<BackendDefinition[]>([]);
  const [form, setForm] = useState<ServiceForm | null>(null);
  const [certificates, setCertificates] = useState<Certificate[]>([]);
  const [relayNodes, setRelayNodes] = useState<Node[]>([]);
  useEffect(() => {
    let cancelled = false;
    const load = () => void api.nodes().then(list => {
      if (!cancelled) setRelayNodes(list.filter(item => item.id !== nodeId));
    }).catch(reason => { if (!cancelled) setError(messageFor(reason, "无法加载节点列表")); });
    load();
    const timer = window.setInterval(load, 8000);
    return () => { cancelled = true; window.clearInterval(timer); };
  }, [nodeId]);
  const [busy, setBusy] = useState(false);
  const [generating, setGenerating] = useState(false);
  // New services are named "<node>-<protocol>" (made unique on the node) until the admin types a name.
  const defaultName = (backendType: string) => {
    const base = `${nodeName}-${{ hysteria2: "hy2", "xray-hysteria2": "hy2", xray: "reality", "mihomo-reality": "reality", "mihomo-anytls": "anytls", "mihomo-ss2022": "ss2022" }[backendType] ?? backendType}`;
    let name = base;
    for (let index = 2; existingNames.includes(name); index++) name = `${base}-${index}`;
    return name;
  };
  const freshForm = (definition: BackendDefinition) => ({ ...emptyService(definition), name: defaultName(definition.backendType) });
  const generate = async (definition: BackendDefinition) => {
    setGenerating(true);
    try {
      // New services get a random port that is free on this node; existing services keep theirs.
      const result = await api.generateBackendDefaults(definition.backendType, service ? undefined : nodeId);
      // Regenerating on an existing service only rotates secrets; its camouflage target stays as configured.
      if (service) { delete result.values.serverName; delete result.values.destination; }
      setForm((current) =>
        current && current.backendType === definition.backendType
          ? { ...current, values: { ...current.values, ...result.values } }
          : current,
      );
    } catch (reason) {
      setError(messageFor(reason, "无法生成默认密钥"));
    } finally {
      setGenerating(false);
    }
  };
  useEffect(() => {
    let cancelled = false;
    void (async () => {
      try {
        const all = await api.backends();
        if (cancelled) return;
        setBackendDefinitions(all);
        setDefinitions(all);
        const definition = service
          ? all.find((item) => item.backendType === service.backendType)
          : all[0];
        if (!definition) {
          setError("当前没有可用的后端定义。");
          return;
        }
        if (service) {
          setForm(formFor(service, definition));
        } else {
          setForm(freshForm(definition));
          void generate(definition);
        }
      } catch (reason) {
        setError(messageFor(reason, "无法加载后端定义"));
      }
    })();
    return () => {
      cancelled = true;
    };
  }, []);
  useEffect(() => {
    if (!form || !supports(form.backendType, "certificate")) return;
    void api.certificates().then((list) => {
      setCertificates(list);
      // Preselect a usable certificate (unexpired, readable) so a new service needs no extra clicks.
      const usable = list.find((item) => !item.sourceError && (!item.expiresAtUtc || new Date(item.expiresAtUtc) > new Date())) ?? list[0];
      if (usable)
        setForm((current) =>
          current && supports(current.backendType, "certificate") && !current.values.certificateId
            ? { ...current, values: { ...current.values, certificateId: usable.id } }
            : current,
        );
    }).catch(reason => setError(messageFor(reason, "无法加载证书")));
  }, [form?.backendType]);
  // Stored secrets arrive as "[REDACTED]"; revealing one loads the real values of all of them into the form.
  const revealSecrets = async () => {
    const redacted = form && (Object.values(form.values).includes(REDACTED) || form.routes.some((route) => route.exit.password === REDACTED));
    if (!service || !form || !redacted) return true;
    try {
      const secrets = await api.request<Record<string, string>>(
        `/api/admin/v1/nodes/${nodeId}/services/${service.id}/secrets`,
      );
      const fields = backendFor(form.backendType).fields;
      setForm((current) => {
        if (!current) return current;
        const values = { ...current.values };
        for (const field of fields)
          if (field.configKey && values[field.key] === REDACTED && secrets[field.configKey] != null)
            values[field.key] = secrets[field.configKey];
        if (values.upstreamProxyPassword === REDACTED && secrets.upstreamProxyPassword != null)
          values.upstreamProxyPassword = secrets.upstreamProxyPassword;
        const routes = current.routes.map((route) => {
          const secret = secrets[`routes.${route.id}.upstreamProxyPassword`];
          return route.exit.password === REDACTED && secret != null ? { ...route, exit: { ...route.exit, password: secret } } : route;
        });
        return { ...current, values, routes };
      });
      return true;
    } catch (reason) {
      setError(messageFor(reason, "无法读取密码"));
      return false;
    }
  };
  const change = (key: string, next: string) =>
    setForm((current) =>
      current
        ? { ...current, values: { ...current.values, [key]: next } }
        : current,
    );
  const switchBackend = (definition: BackendDefinition) => {
    setForm((current) => {
      const next = freshForm(definition);
      // Keep a name the admin typed; replace only the generated one.
      return current && current.name !== defaultName(current.backendType) ? { ...next, name: current.name } : next;
    });
    void generate(definition);
  };
  const submit = async (event: Event) => {
    event.preventDefault();
    if (!form) return;
    setBusy(true);
    try {
      const custom = address.host.trim() || address.port.trim() || address.sni.trim();
      const listenPort = Number(form.values.listenPort) || null;
      const host = address.host.trim() || publicIpv4;
      const port = Number(address.port) || listenPort;
      if (custom && (!host || !port)) {
        setError("请填写连接地址的域名/IP 和端口，或全部留空使用自动地址。");
        return;
      }
      await save(form, service, custom ? { host: host!, port: port!, tlsServerName: address.sni.trim() || null } : null, ipv6Entry);
    } catch (reason) {
      setError(messageFor(reason, "无法保存服务"));
    } finally {
      setBusy(false);
    }
  };
  const renderField = (field: BackendField) => {
    if (!form) return null;
    // Salamander obfuscation is opt-in: it costs noticeable CPU on both ends. Off means no obfs password.
    if (field.key === "obfsPassword") {
      const enabled = (form.values[field.key] ?? "") !== "";
      return (
        <div className="editor-toggle wide" key={field.key}>
          <label className="switch">
            <input
              type="checkbox"
              checked={enabled}
              onChange={(event) => change(field.key, event.currentTarget.checked ? randomSecret() : "")}
            />
            <span />
            Salamander 混淆
          </label>
          <small>让流量特征更难识别，但两端 CPU 占用明显增加，一般不需要。</small>
          {enabled && (
            <label>
              {field.label}
              <PasswordInput
                required
                value={form.values[field.key] ?? ""}
                onValue={(value) => change(field.key, value)}
                beforeReveal={revealSecrets}
              />
            </label>
          )}
        </div>
      );
    }
    if (field.kind === "fixed") {
      const display = field.fixedKind === "boolean" ? (field.fixed === "true" ? "启用" : "禁用") : field.fixed;
      return (
        <div className="fixed-setting" key={field.key}>
          <span>{field.label}</span>
          <strong className="mono">{display}</strong>
        </div>
      );
    }
    if (field.kind === "certificate") {
      return (
        <label key={field.key}>
          证书
          <Select
            ariaLabel="证书"
            required={field.required}
            placeholder={certificates.length ? "选择证书" : "请先在“证书”页添加证书"}
            value={form.values[field.key] ?? ""}
            onChange={(value) => change(field.key, value)}
            options={certificates.map((certificate) => ({
              value: certificate.id,
              label: certificate.name,
              hint: certificateSummary(certificate),
            }))}
          />
        </label>
      );
    }
    if (field.kind === "select") {
      return (
        <label key={field.key}>
          {field.label}
          <Select
            ariaLabel={field.label}
            required={field.required}
            value={form.values[field.key] ?? ""}
            onChange={(value) => change(field.key, value)}
            options={field.options.map((option) => ({ value: option, label: option }))}
          />
        </label>
      );
    }
    if (field.kind === "password")
      return (
        <label key={field.key}>
          {field.label}
          <PasswordInput
            required={field.required}
            value={form.values[field.key] ?? ""}
            placeholder={field.placeholder ?? undefined}
            onValue={(value) => change(field.key, value)}
            beforeReveal={revealSecrets}
          />
        </label>
      );
    return (
      <label key={field.key}>
        {field.label}
        <input
          required={field.required}
          type={field.kind === "number" ? "number" : "text"}
          min={field.min ?? undefined}
          max={field.max ?? undefined}
          className={field.generate ? "mono" : undefined}
          value={form.values[field.key] ?? ""}
          placeholder={field.placeholder ?? undefined}
          onInput={(event) => change(field.key, event.currentTarget.value)}
        />
      </label>
    );
  };
  if (!form || !definitions.length)
    return (
      <Modal title={service ? `编辑 ${service.name}` : "添加服务"} close={close} wide>
        <Loading />
      </Modal>
    );
  const definition = backendFor(form.backendType);
  // Backends grouped by the protocol clients speak; a protocol served by several engines offers an engine choice.
  const protocols = Object.values(
    definitions.reduce<Record<string, BackendDefinition[]>>((groups, item) => {
      (groups[item.protocolId] ??= []).push(item);
      return groups;
    }, {}),
  );
  const engines = definitions.filter((item) => item.protocolId === definition.protocolId);
  // Same protocol, other engine: settings carry over; the version follows the engine and lines need one that routes.
  const switchEngine = (next: BackendDefinition) =>
    setForm((current) => current && {
      ...current,
      backendType: next.backendType,
      version: next.defaultVersion ?? current.version,
      routes: next.features.includes("routes") ? current.routes : [],
    });
  // Fields are placed by role: what an admin usually edits up front, generated keys and fixed values tucked away.
  const keyFields = new Set(["realityPrivateKey", "realityPublicKey", "shortId", "authPassword", "serverKey"]);
  const advancedKeys = new Set(["listenHost"]);
  const portField = definition.fields.find((field) => field.key === "listenPort");
  const fallbackFields = definition.fields.filter((field) => field.section === "fallback");
  const fallbackSummary = [
    ["上传", form.values.fallbackUploadKiBps],
    ["下载", form.values.fallbackDownloadKiBps],
  ].filter(([, rate]) => Number(rate) > 0).map(([label, rate]) => `${label} ${rate} KiB/s`).join(" · ");
  const clearFallback = () => {
    const values = { ...form.values };
    for (const field of fallbackFields) delete values[field.key];
    setForm({ ...form, values });
  };
  const primaryFields = definition.fields.filter(
    (field) => field !== portField && field.section !== "fallback" && !keyFields.has(field.key) && !advancedKeys.has(field.key) && field.kind !== "fixed",
  );
  const secretFields = definition.fields.filter((field) => keyFields.has(field.key));
  const multiRoute = definition.features.includes("routes");
  const defaultExit = exitFrom(form.values);
  const setDefaultExit = (exit: ExitForm) =>
    setForm((current) => current && {
      ...current,
      values: {
        ...current.values,
        upstreamProxyType: exit.type, upstreamProxyHost: exit.host, upstreamProxyPort: exit.port,
        upstreamProxyUsername: exit.username, upstreamProxyPassword: exit.password,
      },
    });
  const setRoute = (id: string, patch: Partial<RouteForm>) =>
    setForm((current) => current && { ...current, routes: current.routes.map((route) => (route.id === id ? { ...route, ...patch } : route)) });
  const relayNode = relayNodes.find((item) => item.id === form.values.relayNodeId);
  return (
    <Modal
      title={service ? `编辑 ${service.name}` : "添加服务"}
      description={`${definition.core} · ${definition.protocol}`}
      close={close}
      wide
    >
      <form className="service-editor" onSubmit={(event) => void submit(event)}>
        {!service && (
          <div className="backend-picker" role="radiogroup" aria-label="协议">
            {protocols.map((group) => {
              const first = group[0];
              const selected = group.some((item) => item.backendType === form.backendType);
              return (
                <label className={selected ? "backend-option selected" : "backend-option"} key={first.protocolId}>
                  <input type="radio" checked={selected} onChange={() => !selected && switchBackend(first)} />
                  <BackendMark badge={first.badge} />
                  <span>
                    <strong>{first.protocol}</strong>
                    <small>{group.length > 1 ? `${group.length} 种内核可选` : first.core}</small>
                  </span>
                </label>
              );
            })}
          </div>
        )}
        {engines.length > 1 && (
          <div className="engine-picker">
            <span>内核</span>
            <div className="segmented" role="radiogroup" aria-label="内核">
              {engines.map((item) => (
                <button
                  key={item.backendType}
                  type="button"
                  role="radio"
                  aria-checked={item.backendType === form.backendType}
                  className={item.backendType === form.backendType ? "active" : ""}
                  onClick={() => switchEngine(item)}
                >
                  {item.core}{item.features.includes("routes") ? " · 多线路" : ""}
                </button>
              ))}
            </div>
            <small>{definition.description}{service && service.backendType !== form.backendType ? " 保存后服务会用新内核重启一次，用户无需更新订阅。" : ""}</small>
          </div>
        )}

        <section className="editor-section">
          <div className="editor-grid">
            <label className="span-2">
              服务名称
              <input required value={form.name} onInput={(event) => setForm({ ...form, name: event.currentTarget.value })} />
            </label>
            {portField && renderField(portField)}
            {primaryFields.map(renderField)}
          </div>
          {fallbackFields.length > 0 ? (
            <details className="editor-disclosure">
              <summary>
                <span>REALITY 回落限速</span>
                <small>{fallbackSummary || "不限速"}</small>
              </summary>
              <p className="field-help">
                仅限制未通过 REALITY 认证的回落连接，每条连接单独计速。上传指发往伪装目标，下载指返回客户端。<br />
                限速留空或填 0 表示不限速。超过免限速额度后开始限速，突发额度默认等于一秒的流量。
              </p>
              <div className="editor-grid">{fallbackFields.map(renderField)}</div>
              {fallbackFields.some((field) => form.values[field.key]) && (
                <button className="button button-secondary" type="button" onClick={clearFallback}>清空回落限速</button>
              )}
            </details>
          ) : fallbackSummary && (
            <p className="field-help">当前内核不支持 REALITY 回落限速，保存后将清除限速设置。</p>
          )}
          {secretFields.length > 0 && (
            <details className="editor-disclosure">
              <summary>
                <span>密钥与标识</span>
                <small>{service ? "已保存，展开可查看或轮换" : generating ? "正在生成…" : "已自动生成"}</small>
              </summary>
              <div className="editor-grid">{secretFields.map(renderField)}</div>
              <button className="button button-secondary" type="button" disabled={busy || generating} onClick={() => void generate(definition)}>
                {generating ? "生成中…" : "重新生成"}
              </button>
            </details>
          )}
        </section>

        <section className="editor-section">
          <header className="editor-section-head">
            <h3>线路</h3>
            <p>{multiRoute
              ? "同一端口、同一伪装下可以挂多条线路，每条在订阅里是独立节点，各走各的出口。"
              : "服务的出站流量从这里离开；选代理后网站看到的是代理的 IP。"}</p>
          </header>
          <ol className="route-list">
            <li className="route-item">
              <div className="route-head">
                <span className="route-name">
                  <strong>{form.name.trim() || "默认线路"}</strong>
                  <small>{multiRoute && form.routes.length ? "默认线路" : "出口"}</small>
                </span>
                <ExitPicker value={defaultExit} onChange={setDefaultExit} />
              </div>
              <ExitFields value={defaultExit} onChange={setDefaultExit} reveal={revealSecrets} api={api} nodeId={nodeId} />
            </li>
            {form.routes.map((route) => (
              <li className="route-item" key={route.id}>
                <div className="route-head">
                  <input
                    className="route-name-input"
                    aria-label="线路名称"
                    maxLength={32}
                    value={route.name}
                    onInput={(event) => setRoute(route.id, { name: event.currentTarget.value })}
                  />
                  <ExitPicker value={route.exit} onChange={(exit) => setRoute(route.id, { exit })} />
                  <button
                    className="icon-button"
                    type="button"
                    aria-label={`删除线路 ${route.name}`}
                    title="删除线路"
                    onClick={() => setForm({ ...form, routes: form.routes.filter((item) => item.id !== route.id) })}
                  >
                    <Trash2 size={15} />
                  </button>
                </div>
                <ExitFields value={route.exit} onChange={(exit) => setRoute(route.id, { exit })} reveal={revealSecrets} api={api} nodeId={nodeId} />
              </li>
            ))}
          </ol>
          {multiRoute && form.routes.length < 16 && (
            <button
              className="add-route"
              type="button"
              onClick={() => setForm({ ...form, routes: [...form.routes, newRoute(form.routes.length + 2)] })}
            >
              <Plus size={15} />添加线路
            </button>
          )}
          {(defaultExit.type === "http" || defaultExit.type === "https" || form.routes.some((route) => route.exit.type === "http" || route.exit.type === "https")) && (
            <p className="field-help">HTTP / HTTPS 代理只转发 TCP，UDP（QUIC、DNS、部分游戏）会被丢弃；代理不可用时连接失败，不会回退直连。</p>
          )}
        </section>

        {definition.features.includes("relay") && (
          <section className="editor-section">
            <header className="editor-section-head">
              <h3>入口</h3>
              <p>{relayNode
                ? `客户端连 ${relayNode.displayName}，由它的 Agent 把 TCP 端口转发到本节点；网站看到的仍是本节点（或线路代理）的 IP。`
                : "客户端直接连本节点。也可以让另一台节点做入口，把流量转发过来。"}</p>
            </header>
            <div className="editor-grid">
              <label className={form.values.relayNodeId ? undefined : "span-2"}>
                入口节点
                <Select
                  ariaLabel="入口节点"
                  value={form.values.relayNodeId ?? ""}
                  onChange={(value) => change("relayNodeId", value)}
                  options={[
                    { value: "", label: "直连本节点" },
                    ...relayNodes.map((item) => ({ value: item.id, label: item.displayName, hint: item.publicIpv4 ?? "未知 IP" })),
                  ]}
                />
              </label>
              {form.values.relayNodeId && (
                <label>
                  入口端口
                  <input type="number" min="1" max="65535" required value={form.values.relayPort ?? ""}
                    onInput={(event) => change("relayPort", event.currentTarget.value)} />
                </label>
              )}
            </div>
          </section>
        )}

        {publicIpv6 && (
          <section className="editor-section">
            <header className="editor-section-head">
              <h3>IPv6</h3>
              <p>节点有公网 IPv6 {publicIpv6}。</p>
            </header>
            <div className="editor-toggle">
              <label className="switch">
                <input type="checkbox" checked={ipv6Entry} disabled={Boolean(address.host.trim())}
                  onChange={(event) => setIpv6Entry(event.currentTarget.checked)} />
                <span />
                提供 IPv6 入口
              </label>
              <small>{address.host.trim() ? "这个服务设置了自定义连接地址，订阅只使用该地址。" : "订阅多一条「IPv6」入口，客户端直接连这个地址。"}</small>
            </div>
            <div className="editor-toggle">
              <label className="switch">
                <input type="checkbox" checked={form.values.ipv4Only === "true"}
                  onChange={(event) => change("ipv4Only", event.currentTarget.checked ? "true" : "")} />
                <span />
                禁用 IPv6 出口
              </label>
              <small>直连出站只用 IPv4，网站看到的是节点的 IPv4 地址。走代理的线路不受影响。</small>
            </div>
          </section>
        )}

        {service && (
          <BackendUpdates api={api} nodeId={nodeId} service={service} refresh={refresh} onPolicyChange={onPolicyChange} setError={setError} />
        )}

        <footer className="editor-footer">
          <button className="button button-secondary" type="button" onClick={close}>取消</button>
          <button className="button button-primary" disabled={busy || generating}>
            {busy ? "正在保存…" : service ? "保存" : "创建服务"}
          </button>
        </footer>
      </form>
    </Modal>
  );
}

const exitLabel = (exit: ExitForm) =>
  exit.type ? `${exit.type.toUpperCase()} · ${exit.host}` : "直连";

const exitOptions: { value: ExitForm["type"]; label: string; hint?: string }[] = [
  { value: "", label: "直连", hint: "本节点出网" },
  { value: "socks5", label: "SOCKS5 代理" },
  { value: "http", label: "HTTP 代理" },
  { value: "https", label: "HTTPS 代理", hint: "到代理走 TLS" },
];

function ExitPicker({ value, onChange }: { value: ExitForm; onChange: (value: ExitForm) => void }) {
  return (
    <div className="exit-picker">
      <Select
        ariaLabel="出口"
        value={value.type}
        onChange={(type) => onChange({ ...value, type: type as ExitForm["type"] })}
        options={exitOptions}
      />
    </div>
  );
}

/** Proxy address and credentials, shown only when the line leaves through a proxy. */
function ExitFields({ value, onChange, reveal, api, nodeId }: {
  value: ExitForm;
  onChange: (value: ExitForm) => void;
  reveal: () => Promise<boolean>;
  api: ApiClient;
  nodeId: string;
}) {
  if (!value.type) return null;
  return (
    <div className="exit-fields">
      <label className="exit-host">
        代理地址
        <input placeholder="如 p.webshare.io" autoComplete="off" required value={value.host}
          onInput={(event) => onChange({ ...value, host: event.currentTarget.value })} />
      </label>
      <label className="exit-port">
        端口
        <input type="number" min="1" max="65535" required value={value.port}
          onInput={(event) => onChange({ ...value, port: event.currentTarget.value })} />
      </label>
      <label>
        用户名
        <input autoComplete="off" placeholder="可选" value={value.username}
          onInput={(event) => onChange({ ...value, username: event.currentTarget.value })} />
      </label>
      <label>
        密码
        <PasswordInput value={value.password} placeholder="可选" onValue={(password) => onChange({ ...value, password })} beforeReveal={reveal} />
      </label>
      <ProxyCheck api={api} nodeId={nodeId} value={value} />
    </div>
  );
}

/** Checks the proxy from the node itself: whether it works, and the IP, country and city traffic leaves from. */
function ProxyCheck({ api, nodeId, value }: { api: ApiClient; nodeId: string; value: ExitForm }) {
  type State = { kind: "idle" } | { kind: "running" } | { kind: "done"; result: ProxyTestStatus } | { kind: "error"; message: string };
  const [state, setState] = useState<State>({ kind: "idle" });
  const run = useRef(0);
  const key = `${value.type}|${value.host}|${value.port}|${value.username}|${value.password}`;
  // Edited fields make an earlier result stale.
  useEffect(() => {
    run.current++;
    setState({ kind: "idle" });
  }, [key]);
  const ready = value.type && value.host.trim() && Number(value.port) >= 1 && Number(value.port) <= 65535;
  const check = async () => {
    const current = ++run.current;
    setState({ kind: "running" });
    try {
      const { id } = await api.startProxyTest(nodeId, {
        type: value.type, host: value.host.trim(), port: Number(value.port),
        username: value.username || null, password: value.password || null,
      });
      const deadline = Date.now() + 30_000;
      while (Date.now() < deadline) {
        await new Promise((resolve) => setTimeout(resolve, 1000));
        if (run.current !== current) return;
        const result = await api.proxyTest(nodeId, id);
        if (result.done) {
          if (run.current === current) setState({ kind: "done", result });
          return;
        }
      }
      if (run.current === current) setState({ kind: "error", message: "节点 30 秒内没有回报结果，可能不在线。" });
    } catch (reason) {
      if (run.current === current) setState({ kind: "error", message: messageFor(reason, "无法检测代理") });
    }
  };
  return (
    <div className="proxy-check">
      <button className="button button-secondary button-small" type="button" disabled={!ready || state.kind === "running"}
        onClick={() => void check()}>
        {state.kind === "running" ? "检测中…" : "检测"}
      </button>
      {state.kind === "idle" && <span className="muted">从这个节点经代理访问一次，看能不能用、从哪个国家出去。</span>}
      {state.kind === "done" && (state.result.succeeded ? (
        <span className="proxy-check-ok">
          可用 · {`${countryFlag(state.result.countryCode)} ${state.result.countryCode ?? ""}`.trim()}
          {state.result.city ? ` ${state.result.city}` : ""} · <span className="mono">{state.result.ip}</span>
          {state.result.latencyMs != null ? ` · ${state.result.latencyMs} ms` : ""}
        </span>
      ) : (
        <span className="proxy-check-error">{state.result.error ?? "代理不可用。"}</span>
      ))}
      {state.kind === "error" && <span className="proxy-check-error">{state.message}</span>}
    </div>
  );
}

function UsersPage({ api, setError }: PageProps) {
  const [users, setUsers] = useState<User[]>(() => readCache<User[]>("users:list") ?? []);
  const [groups, setGroups] = useState<UserGroup[]>(() => readCache<UserGroup[]>("users:groups") ?? []);
  const [groupEditor, setGroupEditor] = useState<{ group: UserGroup | null; name: string; autoInclude: boolean; directOnly: boolean; serviceIds: string[] } | null>(null);
  const [services, setServices] = useState<ServiceRef[]>(() => readCache<ServiceRef[]>("users:services") ?? []);
  const [usage, setUsage] = useState<Usage[]>(() => readCache<Usage[]>("users:usage") ?? []);
  const [previous, setPrevious] = useState<PreviousUsage[]>(() => readCache<PreviousUsage[]>("users:previous") ?? []);
  const [breakdown, setBreakdown] = useState<User | null>(null);
  const [loading, setLoading] = useState(() => !readCache("users:list"));
  const [loadError, setLoadError] = useState("");
  const [editor, setEditor] = useState<{
    user: User | null;
    form: UserForm;
  } | null>(null);
  const load = async (silent = false) => {
    const cached = !!readCache("users:list");
    if (!silent && !cached) {
      setLoading(true);
      setLoadError("");
    }
    try {
      const [nextUsers, nodes, nextUsage, nextGroups, nextPrevious] = await Promise.all([
        api.users(),
        api.nodes(),
        api.usage(),
        api.groups(),
        api.previousUsage().catch(() => [] as PreviousUsage[]),
      ]);
      const nested = await Promise.all(
        nodes.map(async (node) =>
          (await api.services(node.id)).map((service) => ({
            ...service,
            nodeId: node.id,
            nodeName: `${countryFlag(node.countryCode)} ${node.displayName}`.trim(),
          })),
        ),
      );
      setUsers(nextUsers);
      setGroups(nextGroups);
      setServices(nested.flat());
      setUsage(nextUsage);
      setPrevious(nextPrevious);
      writeCache("users:previous", nextPrevious);
      writeCache("users:list", nextUsers);
      writeCache("users:groups", nextGroups);
      writeCache("users:services", nested.flat());
      writeCache("users:usage", nextUsage);
    } catch (reason) {
      if (!silent && !cached) setLoadError(messageFor(reason, "无法加载用户"));
    } finally {
      if (!silent && !cached) setLoading(false);
    }
  };
  useEffect(() => {
    void load();
  }, []);
  useAutoRefresh(() => load(true));
  const save = async (event: Event) => {
    event.preventDefault();
    if (!editor) return;
    try {
      if (editor.user) {
        await api.request(`/api/admin/v1/users/${editor.user.id}`, {
          method: "PUT",
          body: JSON.stringify(userPayload(editor.form)),
        });
      } else {
        const result = await api.createUser(userPayload(editor.form));
        setError(`已创建 ${result.user.username}，对方登录后在“我的订阅”里查看自己的订阅链接。`);
      }
      setEditor(null);
      await load(true);
    } catch (reason) {
      setError(messageFor(reason, "无法保存用户"));
    }
  };
  const remove = async (user: User) => {
    if (!confirm(`确定删除用户“${user.username}”？其会话与订阅将失效。`))
      return;
    try {
      await api.request(`/api/admin/v1/users/${user.id}`, { method: "DELETE" });
      await load(true);
    } catch (reason) {
      setError(messageFor(reason, "无法删除用户"));
    }
  };
  const resetTraffic = async (user: User) => {
    if (!confirm(`立即清零“${user.username}”的已用流量？因超额停用的服务会恢复。`)) return;
    try {
      await api.request<void>(`/api/admin/v1/users/${user.id}/traffic/reset`, { method: "POST" });
      await load(true);
      setError(`已重置 ${user.username} 的流量。`);
    } catch (reason) {
      setError(messageFor(reason, "无法重置流量"));
    }
  };
  const setGroup = async (user: User, groupId: string) => {
    try {
      await api.request(`/api/admin/v1/users/${user.id}`, {
        method: "PUT",
        body: JSON.stringify({
          username: user.username,
          password: null,
          role: user.role,
          enabled: user.enabled,
          trafficLimitBytes: user.trafficLimitBytes,
          trafficResetDay: user.trafficResetDay ?? null,
          expiresAtUtc: user.expiresAtUtc,
          groupId,
        }),
      });
      await load(true);
      setError(`已将 ${user.username} 移到“${groups.find((group) => group.id === groupId)?.name}”。`);
    } catch (reason) {
      setError(messageFor(reason, "无法修改用户组"));
    }
  };
  const saveGroup = async (event: Event) => {
    event.preventDefault();
    if (!groupEditor) return;
    try {
      await api.saveGroup(groupEditor.group?.id ?? null, {
        name: groupEditor.name,
        autoIncludeNewServices: groupEditor.autoInclude,
        directOnly: groupEditor.directOnly,
        serviceIds: groupEditor.serviceIds,
      });
      setGroupEditor(null);
      await load(true);
      setError("用户组已保存，成员的服务权限已同步。");
    } catch (reason) {
      setError(reason instanceof ApiError && reason.status === 409 ? "已有同名用户组。" : messageFor(reason, "无法保存用户组"));
    }
  };
  const removeGroup = async (group: UserGroup) => {
    if (!confirm(`删除用户组“${group.name}”？其 ${group.memberCount} 名成员会移到默认组。`)) return;
    try {
      await api.deleteGroup(group.id);
      await load(true);
      setError("用户组已删除。");
    } catch (reason) {
      setError(messageFor(reason, "无法删除用户组"));
    }
  };
  if (!loading && loadError)
    return (
      <Page
        title="用户与访问"
      >
        <ErrorState message={loadError} retry={() => void load()} />
      </Page>
    );
  return (
    <Page
      title="用户与访问"
      actions={
        <>
          <button
            className="button button-secondary"
            type="button"
            onClick={() => setGroupEditor({ group: null, name: "", autoInclude: false, directOnly: false, serviceIds: [] })}
          >
            新建用户组
          </button>
          <button
            className="button button-primary"
            type="button"
            onClick={() => setEditor({ user: null, form: { ...emptyUser, groupId: groups.find((group) => group.isDefault)?.id ?? "" } })}
          >
            添加用户
          </button>
        </>
      }
    >
      {!loading && (
        <section className="group-section">
          <div className="section-toolbar">
            <div>
              <h2>用户组</h2>
              <span>组内成员可以使用组里勾选的服务；调整组或更换成员的组后会自动同步。</span>
            </div>
          </div>
          <div className="group-grid">
            {groups.map((group) => (
              <article className="card group-card" key={group.id}>
                <div>
                  <strong>
                    {group.name}
                    {group.isDefault && <span className="badge">默认</span>}
                  </strong>
                  <small>
                    {group.serviceIds.length} 个服务 · {group.memberCount} 名成员
                    {group.autoIncludeNewServices ? " · 新服务自动加入" : ""}
                    {group.directOnly ? " · 禁用代理线路" : ""}
                  </small>
                  <div className="service-tags">
                    {group.serviceIds.slice(0, 6).map((id) => {
                      const service = services.find((item) => item.id === id);
                      return service ? <span key={id}>{service.nodeName} · {service.name}</span> : null;
                    })}
                    {group.serviceIds.length > 6 && <span>+{group.serviceIds.length - 6}</span>}
                  </div>
                </div>
                <div className="row-actions">
                  <button
                    className="button button-secondary button-small"
                    type="button"
                    onClick={() => setGroupEditor({ group, name: group.name, autoInclude: group.autoIncludeNewServices, directOnly: group.directOnly, serviceIds: group.serviceIds })}
                  >
                    编辑
                  </button>
                  {!group.isDefault && (
                    <button className="link-button" type="button" onClick={() => void removeGroup(group)}>
                      删除
                    </button>
                  )}
                </div>
              </article>
            ))}
          </div>
        </section>
      )}
      {loading ? (
        <Loading />
      ) : users.length ? (
        <div className="user-grid">
          {users.map((user) => {
            const total = usage
              .filter((row) => row.userId === user.id)
              .reduce(
                (sum, row) => sum + row.uploadBytes + row.downloadBytes,
                0,
              );
            return (
              <article className="card user-card" key={user.id}>
                <header>
                  <div className="avatar">
                    {user.username.slice(0, 1).toUpperCase()}
                  </div>
                  <div>
                    <h2>{user.username}</h2>
                    <p>
                      {user.role === "Admin" ? "管理员" : "普通用户"} ·{" "}
                      {user.enabled ? "已启用" : "已停用"}
                    </p>
                  </div>
                  <div className="row-actions">
                    <button
                      className="button button-secondary"
                      type="button"
                      onClick={() =>
                        setEditor({
                          user,
                          form: {
                            username: user.username,
                            password: "",
                            role: user.role,
                            enabled: user.enabled,
                            trafficLimitGb: gbFromBytes(user.trafficLimitBytes),
                            trafficResetDay: user.trafficResetDay?.toString() ?? "",
                            expiresAtUtc: toLocalDate(user.expiresAtUtc),
                            groupId: user.groupId ?? "",
                          },
                        })
                      }
                    >
                      编辑
                    </button>
                    <button
                      className="more-button"
                      type="button"
                      onClick={() => void remove(user)}
                    >
                      删除
                    </button>
                  </div>
                </header>
                <div className="user-facts">
                  <button className="usage-fact" type="button" title="查看各节点用量" onClick={() => setBreakdown(user)}>
                    <b>已用流量</b>
                    <span>{formatBytes(total)}<ChevronRight size={13} aria-hidden="true" /></span>
                    {(() => {
                      const last = previous.find((item) => item.userId === user.id);
                      return last && <small>上期 {formatBytes(last.entries.reduce((sum, entry) => sum + entry.uploadBytes + entry.downloadBytes, 0))}</small>;
                    })()}
                  </button>
                  <span>
                    <b>流量上限</b>
                    {user.trafficLimitBytes === null
                      ? "不限"
                      : formatBytes(user.trafficLimitBytes)}
                  </span>
                  <span>
                    <b>流量重置</b>
                    {user.trafficResetDay ? `每月 ${user.trafficResetDay} 日` : "不重置"}
                  </span>
                  <span>
                    <b>有效期</b>
                    {user.expiresAtUtc ? formatDate(user.expiresAtUtc) : "永久"}
                  </span>
                </div>
                <div className="user-group-row">
                  <span>用户组</span>
                  <Select
                    ariaLabel={`${user.username} 的用户组`}
                    value={user.groupId ?? ""}
                    onChange={(value) => void setGroup(user, value)}
                    options={groups.map((group) => ({ value: group.id, label: group.name, hint: `${group.serviceIds.length} 个服务` }))}
                  />
                </div>
                <footer>
                  <button
                    className="link-button card-footer-end"
                    type="button"
                    disabled={total === 0}
                    onClick={() => void resetTraffic(user)}
                  >
                    重置流量
                  </button>
                </footer>
              </article>
            );
          })}
        </div>
      ) : (
        <section className="card">
          <Empty
            title="尚无用户"
            description="创建账户后可授予一个或多个节点上的服务。"
            action={
              <button
                className="button button-primary"
                type="button"
                onClick={() => setEditor({ user: null, form: emptyUser })}
              >
                添加用户
              </button>
            }
          />
        </section>
      )}
      {breakdown && (
        <UsageBreakdown
          user={breakdown}
          usage={usage.filter((row) => row.userId === breakdown.id)}
          services={services}
          previous={previous.find((item) => item.userId === breakdown.id) ?? null}
          close={() => setBreakdown(null)}
        />
      )}
      {groupEditor && (
        <Modal
          title={groupEditor.group ? `编辑 ${groupEditor.group.name}` : "新建用户组"}
          description="成员可以使用这里勾选的服务，保存后立即同步到所有成员。"
          close={() => setGroupEditor(null)}
        >
          <form className="modal-form" onSubmit={(event) => void saveGroup(event)}>
            <label>
              组名
              <input
                required
                maxLength={64}
                placeholder="例如 VIP、试用"
                value={groupEditor.name}
                onInput={(event) => setGroupEditor({ ...groupEditor, name: event.currentTarget.value })}
              />
            </label>
            <label className="switch">
              <input
                type="checkbox"
                checked={groupEditor.autoInclude}
                onChange={(event) => setGroupEditor({ ...groupEditor, autoInclude: event.currentTarget.checked })}
              />
              <span />
              以后新建的服务自动加入本组
            </label>
            <label className="switch">
              <input
                type="checkbox"
                checked={groupEditor.directOnly}
                onChange={(event) => setGroupEditor({ ...groupEditor, directOnly: event.currentTarget.checked })}
              />
              <span />
              禁止使用代理线路
            </label>
            <p className="field-help">开启后，本组成员只能用直连出去的线路：经 HTTP / SOCKS 代理出去的线路不会出现在订阅里，节点也不接受他们的连接。</p>
            <div className="group-services">
              {[...new Set(services.map((service) => service.nodeName))].map((nodeName) => (
                <fieldset key={nodeName}>
                  <legend>{nodeName}</legend>
                  {services.filter((service) => service.nodeName === nodeName).map((service) => {
                    const supported = isMultiUserBackend(service.backendType);
                    return (
                      <label className={`grant-option${supported ? "" : " disabled"}`} key={service.id}>
                        <input
                          type="checkbox"
                          disabled={!supported}
                          checked={groupEditor.serviceIds.includes(service.id)}
                          onChange={(event) =>
                            setGroupEditor({
                              ...groupEditor,
                              serviceIds: event.currentTarget.checked
                                ? [...groupEditor.serviceIds, service.id]
                                : groupEditor.serviceIds.filter((id) => id !== service.id),
                            })
                          }
                        />
                        <span>
                          <strong>{service.name}</strong>
                          <small>{backendFor(service.backendType).core}{supported ? "" : " · 不支持独立用户"}</small>
                        </span>
                      </label>
                    );
                  })}
                </fieldset>
              ))}
              {!services.length && <p className="muted">还没有服务。</p>}
            </div>
            <footer>
              <button className="button button-secondary" type="button" onClick={() => setGroupEditor(null)}>
                取消
              </button>
              <button className="button button-primary">保存用户组</button>
            </footer>
          </form>
        </Modal>
      )}
      {editor && (
        <UserEditor
          groups={groups}
          value={editor}
          setValue={setEditor}
          save={save}
          close={() => setEditor(null)}
        />
      )}
    </Page>
  );
}

function UserEditor({
  groups,
  value,
  setValue,
  save,
  close,
}: {
  groups: UserGroup[];
  value: { user: User | null; form: UserForm };
  setValue: (value: { user: User | null; form: UserForm }) => void;
  save: (event: Event) => Promise<void>;
  close: () => void;
}) {
  const form = value.form;
  const update = (next: Partial<UserForm>) =>
    setValue({ ...value, form: { ...form, ...next } });
  return (
    <Modal
      title={value.user ? `编辑 ${value.user.username}` : "添加用户"}
      description="密码至少 6 个字符。用户能用哪些服务由所在用户组决定。"
      close={close}
    >
      <form className="modal-form" onSubmit={(event) => void save(event)}>
        <div className="form-grid">
          <label>
            用户名
            <input
              required
              minLength={3}
              maxLength={64}
              value={form.username}
              onInput={(event) =>
                update({ username: event.currentTarget.value })
              }
            />
          </label>
          <label>
            {value.user ? "新密码（留空则不修改）" : "密码"}
            <PasswordInput
              required={!value.user}
              minLength={6}
              autoComplete="new-password"
              value={form.password}
              onValue={(password) => update({ password })}
            />
          </label>
          <label>
            角色
            <Select
              ariaLabel="角色"
              value={form.role}
              onChange={(value) => update({ role: value as UserForm["role"] })}
              options={[
                { value: "User", label: "普通用户" },
                { value: "Admin", label: "管理员" },
              ]}
            />
          </label>
          <label>
            用户组
            <Select
              ariaLabel="用户组"
              value={form.groupId}
              onChange={(value) => update({ groupId: value })}
              options={groups.map((group) => ({ value: group.id, label: group.name, hint: `${group.serviceIds.length} 个服务` }))}
            />
          </label>
          <label>
            流量上限（GB）
            <input
              type="number"
              min="0"
              step="0.01"
              max="8388608"
              inputMode="decimal"
              placeholder="留空表示不限"
              value={form.trafficLimitGb}
              onInput={(event) =>
                update({ trafficLimitGb: event.currentTarget.value })
              }
            />
          </label>
          <label>
            流量重置
            <Select
              ariaLabel="流量重置"
              value={form.trafficResetDay}
              options={[
                { value: "", label: "不重置" },
                ...Array.from({ length: 28 }, (_, index) => ({
                  value: String(index + 1),
                  label: `每月 ${index + 1} 日`,
                })),
              ]}
              onChange={(value) => update({ trafficResetDay: value })}
            />
          </label>
          <label>
            到期时间
            <input
              type="datetime-local"
              value={form.expiresAtUtc}
              onInput={(event) =>
                update({ expiresAtUtc: event.currentTarget.value })
              }
            />
          </label>
          <label className="switch form-switch">
            <input
              type="checkbox"
              checked={form.enabled}
              onChange={(event) =>
                update({ enabled: event.currentTarget.checked })
              }
            />
            <span />
            账户已启用
          </label>
        </div>
        <footer>
          <button
            className="button button-secondary"
            type="button"
            onClick={close}
          >
            取消
          </button>
          <button className="button button-primary">保存用户</button>
        </footer>
      </form>
    </Modal>
  );
}

function SectionTitle({
  title,
  description,
}: {
  title: string;
  description: string;
}) {
  return (
    <div className="section-heading">
      <div>
        <h2>{title}</h2>
        <p>{description}</p>
      </div>
    </div>
  );
}
function NodeSummary({ node }: { node: Node }) {
  return (
    <div className="node-summary">
      <i className={node.online ? "online-dot" : node.agentId ? "offline-dot" : "pending-dot"} />
      <span>
        <strong><NodeName node={node} /></strong>
        <small>
          {node.online ? "在线" : node.agentId ? "离线" : "等待安装"}
          {node.trafficSuspended && <span className="text-danger"> · 流量超额停服</span>}
          {node.publicIpv4 && <span className="mono"> · {node.publicIpv4}</span>}
        </small>
      </span>
    </div>
  );
}
function StatusBadge({
  status,
  enabled,
}: {
  status: number;
  enabled: boolean;
}) {
  const labels = [
    "未知",
    "安装中",
    "已停止",
    "启动中",
    "运行中",
    "停止中",
    "失败",
    "更新中",
    "正在重启",
    "重启退避",
  ];
  return (
    <>
      <span key={status} className={`badge live-badge status-${status}`}>
        {labels[status] ?? "未知"}
      </span>
      {!enabled && <span className="badge disabled">配置停用</span>}
    </>
  );
}
function agentUpdateLabel(node: Node) {
  const labels: Record<Node["agentUpdateStatus"], string> = {
    UpToDate: "已是最新版本",
    Available: `可更新至 ${node.latestAgentVersion ?? "最新版"}`,
    Requested: `正在更新到 ${node.desiredAgentVersion}`,
    Downloading: `正在下载 ${node.desiredAgentVersion}`,
    Staged: "更新已准备，等待应用",
    Applying: "正在应用更新",
    WaitingForReconnect: "等待 Agent 重新上线",
    Succeeded: "已更新",
    Failed: "更新失败",
  };
  return labels[node.agentUpdateStatus];
}
/** Maps the Agent's machine-readable update error code to an actionable explanation. */
function agentUpdateErrorLabel(code: string) {
  const labels: Record<string, string> = {
    install_dir_not_writable: "安装目录不可写，请在节点上重新运行一次安装命令修复权限",
    permission_denied: "权限不足，请在节点上重新运行一次安装命令修复权限",
    insufficient_space: "磁盘空间不足",
    download_failed: "下载更新包失败，请检查节点到 Panel 的网络",
    download_timeout: "下载更新包超时",
    sha256_mismatch: "更新包校验失败",
    size_mismatch: "更新包大小不符",
    self_test_start_failed: "新版本无法执行（安装目录可能挂载了 noexec 或被 SELinux 拦截）",
    self_test_timeout: "新版本自检超时",
    self_test_failed: "新版本自检失败",
    exec_failed: "切换到新版本失败，已回滚",
    restart_failed: "重启后未能启动新版本，已回滚",
    startup_failed: "新版本启动失败，已回滚",
    verification_restart: "新版本未能完成首次同步，已回滚",
    update_interrupted: "更新过程被中断",
    update_failed: "旧版 Agent 未报告具体原因；在节点上重新运行一次安装命令即可修复并升级",
  };
  if (labels[code]) return labels[code];
  const http = code.match(/^download_http_(\d+)$/);
  if (http) return `下载更新包失败（HTTP ${http[1]}）`;
  return code;
}
const formatDate = (value: string) =>
  new Date(value).toLocaleString("zh-CN", {
    dateStyle: "medium",
    timeStyle: "short",
  });
const toLocalDate = (value: string | null) =>
  value
    ? new Date(
        new Date(value).getTime() - new Date(value).getTimezoneOffset() * 60000,
      )
        .toISOString()
        .slice(0, 16)
    : "";

/** Where a user's traffic went, per node and service; the admin's view of the same breakdown users see. */
function UsageBreakdown({ user, usage, services, previous, close }: {
  user: User;
  usage: Usage[];
  services: ServiceRef[];
  previous: PreviousUsage | null;
  close: () => void;
}) {
  const byId = new Map(services.map((service) => [service.id, service]));
  const current: UsageEntry[] = usage.map((row) => {
    const service = byId.get(row.serviceId);
    return {
      serviceId: row.serviceId,
      nodeKey: service?.nodeId ?? "deleted",
      nodeName: service?.nodeName ?? "已删除的服务",
      serviceName: service?.name ?? "已删除",
      upload: row.uploadBytes,
      download: row.downloadBytes,
    };
  });
  return (
    <Modal title={`${user.username} 的流量`} description="按节点和服务统计，上传与下载合计。" close={close}>
      <UsageBreakdownView current={current} previous={previous} />
    </Modal>
  );
}
