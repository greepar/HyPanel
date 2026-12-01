export type Theme = 'light' | 'dark' | 'system'
export type NodeTab = 'overview' | 'services' | 'network' | 'logs' | 'settings'
export type AdminRoute = 'overview' | 'nodes' | 'users' | 'rules' | 'certificates' | 'webhooks' | 'settings' | `nodes/${string}/${NodeTab}`
export type AppRoute = AdminRoute | 'subscription'
export type Role = 'Admin' | 'User'
export type ServerUpdate = { currentVersion: string; latestVersion: string | null; deploymentMode: 'BareMetal' | 'Docker'; updateAvailable: boolean; status: string; error: string | null }
export type GlobalSettings = { agentUpdateDefaultPolicy: 'Manual' | 'Auto'; backendUpdateDefaultPolicy: 'Manual' | 'Auto'; githubMirrorBaseUrl: string | null; agentReleaseVersion: string | null; backendReleases: Record<string, string>; server: ServerUpdate; dataDirectory: string; databaseSizeBytes: number; panelUrl: string | null; currentUrl: string }
export type CertificateKind = 'Upload' | 'Path' | 'Acme'
export type AcmeChallenge = 'http' | 'tls' | 'cloudflare'
export type Certificate = { id: string; name: string; kind: CertificateKind; createdAtUtc: string; notBeforeUtc: string | null; expiresAtUtc: string | null; fingerprint: string | null; subject: string | null; san: string[]; usedBy: number; certificatePath: string | null; privateKeyPath: string | null; acmeEmail: string | null; acmeChallenge: AcmeChallenge | null; hasAcmeDnsToken: boolean; sourceCheckedAtUtc: string | null; sourceError: string | null; acmeStatus?: AcmeStatus | null; acmeError?: string | null; acmeAttemptedAtUtc?: string | null }
/** Where a Panel-issued ACME certificate stands. */
export type AcmeStatus = 'Pending' | 'Issuing' | 'Issued' | 'Failed' | 'WaitingForService'
export type CertificateRequest = { name: string; kind: CertificateKind; certificatePem?: string; privateKeyPem?: string; certificatePath?: string; privateKeyPath?: string; domain?: string; acmeEmail?: string; acmeChallenge?: AcmeChallenge; acmeDnsToken?: string }
export type Backup = { id: string; createdAtUtc: string; sizeBytes: number; serverVersion: string; schemaVersion: number }
export type BackupValidation = { validationId: string; valid: boolean; error: string | null; formatVersion: number | null; createdAtUtc: string | null; serverVersion: string | null; schemaVersion: number | null; databaseSizeBytes: number | null; databaseIntegrity: boolean; masterKeyCompatible: boolean }

export type User = {
  id: string
  username: string
  role: Role
  enabled: boolean
  trafficLimitBytes: number | null
  expiresAtUtc: string | null
  groupId?: string | null
  /** Day of month (1-28) usage restarts; null never resets. */
  trafficResetDay?: number | null
}

export type UserGroup = { id: string; name: string; isDefault: boolean; autoIncludeNewServices: boolean; directOnly: boolean; serviceIds: string[]; memberCount: number }

export type NodeMetrics = {
  observedAt: string
  uptimeSeconds: number
  cpuUsagePercent: number
  memoryTotalBytes: number
  memoryAvailableBytes: number
  diskTotalBytes: number
  diskAvailableBytes: number
  networkUploadBytes: number
  networkDownloadBytes: number
}

export type Node = {
  id: string
  displayName: string
  /** ISO 3166-1 alpha-2 reported by the Agent, e.g. "GB". */
  countryCode?: string | null
  /** The city found from the node's IP, as subscriptions would show it. */
  detectedCity?: string | null
  /** The admin's own city for subscriptions, replacing the detected one. */
  cityOverride?: string | null
  agentId: string | null
  online: boolean
  lastSeenAt: string | null
  reportedVersion: string | null
  platform: string | null
  desiredRevision: number
  appliedRevision: number | null
  metrics: NodeMetrics | null
  agentUpdatePolicy: 'Manual' | 'Auto'
  latestAgentVersion: string | null
  desiredAgentVersion: string | null
  agentUpdateStatus: 'UpToDate' | 'Available' | 'Requested' | 'Downloading' | 'Staged' | 'Applying' | 'WaitingForReconnect' | 'Succeeded' | 'Failed'
  agentUpdateError: string | null
  publicIpv4?: string | null
  publicIpv6?: string | null
  trafficUploadBytes?: number
  trafficDownloadBytes?: number
  trafficResetDay?: number | null
  trafficPeriodStart?: string | null
  /** Monthly cap on billed traffic; null for none. */
  trafficLimitBytes?: number | null
  /** How the provider bills: 'Both' counts proxy traffic twice, 'Outbound' once. */
  trafficBilling?: 'Both' | 'Outbound'
  /** The cap was reached: every service on the node is stopped until the counter resets. */
  trafficSuspended?: boolean
}

/** The traffic the provider bills for the node's proxy traffic so far. */
export const billedTraffic = (node: Node) =>
  ((node.trafficUploadBytes ?? 0) + (node.trafficDownloadBytes ?? 0)) * (node.trafficBilling === 'Outbound' ? 1 : 2)

export type Runtime = {
  status: number
  backendVersion: string | null
  trafficUploadBytes: number | null
  trafficDownloadBytes: number | null
  observedAtUtc: string
  errorCode: string | null
  errorMessage: string | null
}

export type Service = {
  id: string
  name: string
  backendType: string
  backendVersion: string
  enabled: boolean
  configSchemaVersion: number
  configJson: string
  runtime: Runtime | null
  backendUpdatePolicy: 'Manual' | 'Auto'
  latestBackendVersion: string | null
  ipv6Entry?: boolean
}

export type Usage = {
  userId: string
  serviceId: string
  uploadBytes: number
  downloadBytes: number
  updatedAtUtc: string
}
/** The period a user's latest traffic reset closed, per service (names as they were then). */
export type PreviousUsage = {
  userId: string
  startUtc: string
  endUtc: string
  entries: { serviceId: string; nodeName: string; serviceName: string; countryCode: string | null; uploadBytes: number; downloadBytes: number }[]
}
export type UserServiceAccess = { serviceId: string; credentialStatus: 'Active' | 'Revoked' | 'Unsupported'; multiUser: boolean; perUserTraffic: boolean; trafficStats: boolean }

export type HealthIssue = {
  kind: string
  nodeId: string
  nodeDisplayName: string
  serviceId: string | null
  serviceName: string | null
  errorCode: string | null
  errorMessage: string | null
}

export type HealthSummary = {
  observedAtUtc: string
  counts: {
    nodesTotal: number
    nodesOnline: number
    nodesDrifted: number
    servicesTotal: number
    servicesRunning: number
    servicesFailed: number
    servicesStoppedOrUnknown: number
  }
  issues: HealthIssue[]
}


export type PublicEndpoint = { host: string; port: number; tlsServerName: string | null }
export type ServiceDiagnostic = { commandId: string; status: 'Pending' | 'Running' | 'Succeeded' | 'Failed' | 'Expired'; createdAtUtc: string; startedAtUtc: string | null; completedAtUtc: string | null; expiresAtUtc: string | null; errorCode: string | null; errorMessage: string | null; output: string | null }
/** One output line of a service as the Server keeps it; `number` keeps rising across Agent restarts. */
export type ServiceLogLine = { number: number; receivedAtUtc: string; text: string }
/** `reset` means the Server lost the history the cursor points into (it restarted): start over. */
export type ServiceLogPage = { lines: ServiceLogLine[]; cursor: number; reset: boolean }
export type NodeIdentity = Pick<Node, 'id' | 'displayName'>
export type ServiceRef = Service & { nodeId: string; nodeName: string }
/** Traffic limit is edited in GiB; an empty reset day means usage never resets. */
export type UserForm = { username: string; password: string; role: Role; enabled: boolean; trafficLimitGb: string; trafficResetDay: string; expiresAtUtc: string; groupId: string }

export type BackendFieldKind = 'text' | 'password' | 'number' | 'certificate' | 'select' | 'fixed'
export type BackendField = {
  key: string
  configKey: string | null
  label: string
  kind: BackendFieldKind
  required: boolean
  secret: boolean
  generate: boolean
  defaultValue: string | null
  placeholder: string | null
  options: string[]
  fixed: string | null
  fixedKind: 'string' | 'number' | 'boolean' | null
  min: number | null
  max: number | null
  section: string
}
export type BackendDefinition = {
  backendType: string
  name: string
  core: string
  protocol: string
  description: string
  badge: string
  defaultVersion: string | null
  fields: BackendField[]
  /** Program that runs it on the node (its released binary), e.g. 'xray' or 'hysteria2'. */
  engine: string
  /** What clients speak, e.g. 'vless-reality' or 'hysteria2'; several engines may serve one protocol. */
  protocolId: string
  features: BackendFeature[]
}

/** What a backend supports; the UI asks for features instead of checking backend names. */
export type BackendFeature = 'multiUser' | 'controlPort' | 'routes' | 'relay' | 'certificate' | 'portHopping' | 'acmeCertificate'


/** How traffic leaves: directly (type '') or through an HTTP / HTTPS / SOCKS5 proxy. */
export type ExitForm = { type: '' | 'http' | 'https' | 'socks5'; host: string; port: string; username: string; password: string }
/** An extra line of a REALITY service: same port and camouflage, its own subscription entry and exit. */
export type RouteForm = { id: string; name: string; exit: ExitForm }
export type ServiceForm = { backendType: string; name: string; version: string; values: Record<string, string>; routes: RouteForm[] }
export type ServicePayload = { name: string; backendType: string; backendVersion: string; configSchemaVersion: 1; configJson: string }


export type WebhookDelivery = { id: string; webhookId: string; event: string; title: string; attempt: number; success: boolean; statusCode: number | null; error: string | null; attemptedAtUtc: string }
/** A webhook as listed; the URL is shown as scheme and host only, since bot URLs carry their token. */
/** Header values come back as "[REDACTED]"; sending that back keeps the saved value. */
export type WebhookHeader = { name: string; value: string }
export type Webhook = { id: string; name: string; urlPreview: string; bodyTemplate: string; events: string[] | null; enabled: boolean; createdAtUtc: string; updatedAtUtc: string; lastDelivery: WebhookDelivery | null; headers: WebhookHeader[] }
export type WebhookEvent = { type: string; group: string; label: string }
export type WebhookList = { webhooks: Webhook[]; events: WebhookEvent[]; deliveries: WebhookDelivery[]; defaultTemplate: string }
/** url null keeps the stored one; events null means all. */
export type WebhookSave = { name: string; url: string | null; bodyTemplate: string; events: string[] | null; enabled: boolean; headers: WebhookHeader[] }
/** A sign-in attempt from the login log; username is what was typed (null for an unknown passkey). */
export type LoginEvent = { id: string; occurredAtUtc: string; username: string | null; method: 'Password' | 'Passkey' | 'Setup'; result: 'Success' | 'Failed' | 'Locked'; ipAddress: string; userAgent: string | null }
