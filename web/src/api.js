const STORAGE_KEY = 'mobyguard_session'

const ERROR_MESSAGES = {
  _invalidCredentials: 'Invalid username or password.',
  _userIsInactive: 'This account has been deactivated.',
  _serviceAccountCannotLogin: 'Service accounts can only authenticate via Docker CLI (/api/v1/Token), not the web UI.',
  _tooManyRequests: 'Too many failed sign-in attempts. Please wait and try again. The wait gets longer with each failed attempt, up to 30 minutes.',
  _userNotFound: 'User not found.',
  _userAlreadyExists: 'A user with that username already exists.',
  _invalidUserDescription: 'The description can be at most 500 characters.',
  _invalidUsername: 'Username must be 2–64 characters, start with a letter or number, and contain only letters, numbers, dots (.), underscores (_), or hyphens (-).',
  _cannotDeleteYourself: 'You cannot delete your own account.',
  _cannotChangeOwnTypeOrStatus: 'You cannot demote or deactivate your own admin account.',
  _cannotModifyRootAdmin: 'The initial root admin account cannot be deleted, disabled, demoted, or modified by another admin.',
  _invalidCurrentPassword: 'Your current password is incorrect.',
  _passwordPolicyViolation: 'Password must be 8–64 characters and include uppercase, lowercase, number, and symbol (no spaces).',
  _passwordBlacklisted: 'This password is on the common password blacklist or contains your username. Choose a stronger password.',
  _userTypeNotFound: 'Role / UserType not found.',
  _userTypeAlreadyExists: 'That role already exists.',
  _cannotDeleteSystemUserType: 'Built-in system roles (Admin, User, Service) cannot be modified or deleted.',
  _userTypeInUse: 'Cannot delete a role that is currently assigned to users.',
  _repositoryPermissionNotFound: 'Repository permission rule not found.',
  _repositoryPermissionAlreadyExists: 'A permission rule for this user and repository pattern already exists.',
  _invalidRepositoryPattern: 'Invalid pattern. Use "*", "namespace/*", or a lowercase repository name like "team-a/app".',
  _invalidRepositoryName: 'Invalid repository name. Use lowercase OCI repository names without path traversal or special characters.',
  _invalidManifestReference: 'Invalid tag or digest reference.',
  _invalidTokenService: 'Invalid registry token service audience.',
  _invalidUsernamePattern: 'Invalid wildcard username pattern. Use a prefix ending with "*", such as "rpi-*" or "device_*".',
  _noPermissionActionsSelected: 'Select at least one action (Pull, Push, or Delete).',
  _setupAlreadyCompleted: 'Initial setup has already been completed.',
  _invalidSetupToken: 'Invalid one-time setup token. Check the MobyGuard container logs for the token.',
  _registryRepositoryAccessDenied: 'You do not have permission for this repository operation.',
  _registryManifestNotFound: 'Manifest or tag not found in the Docker Registry.',
  _registryUpstreamError: 'MobyGuard could not reach the registry, or the registry refused its token. Check REGISTRY_URL in .env (RegistryTokenOptions:RegistryUrl without Docker Compose) and the REGISTRY_AUTH_TOKEN settings of the registry.',
  _retentionPolicyNotFound: 'Retention policy not found.',
  _retentionPolicyAlreadyExists: 'A retention policy with that name already exists.',
  _retentionRunInProgress: 'Another retention run is deleting images right now. Try again when it has finished.',
  _retentionRunNotFound: 'That retention run is no longer available. Its result is in the audit log.',
  _invalidRetentionPolicyRule: 'Specify a policy name and at least one retention rule (Keep Last N Tags >= 1 or Max Age Days >= 1).',
  _invalidProtectedTagPattern: 'Invalid protected tag pattern. Use tag characters (letters, digits, "_", ".", "-") plus "*" and "?" wildcards, separated by commas or spaces.',
  _webhookSubscriptionNotFound: 'Webhook subscription not found.',
  _webhookSubscriptionAlreadyExists: 'A webhook subscription with that name already exists.',
  _invalidWebhookSubscription: 'Provide a valid name, provider (Slack, Discord, or Teams), public HTTPS URL, and at least one event trigger.',
  _csrfValidationFailed: 'Security verification failed. Refresh the page and try again.',
  _internalServerError: 'An unexpected server error occurred.'
}

export function formatErrorMessage(codeOrMessage) {
  if (!codeOrMessage) return 'Request failed.'
  return ERROR_MESSAGES[codeOrMessage] || codeOrMessage
}

export function loadSession() {
  try {
    const raw = localStorage.getItem(STORAGE_KEY)
    return raw ? JSON.parse(raw) : null
  } catch {
    return null
  }
}

export function saveSession(session) {
  if (!session) {
    localStorage.removeItem(STORAGE_KEY)
  } else {
    localStorage.setItem(STORAGE_KEY, JSON.stringify({
      id: session.id,
      username: session.username,
      userType: session.userType
    }))
  }
}

async function request(method, path, body) {
  const headers = {}
  if (body !== undefined) {
    headers['Content-Type'] = 'application/json'
  }

  const res = await fetch(path, {
    method,
    headers,
    credentials: 'same-origin',
    body: body !== undefined ? JSON.stringify(body) : undefined
  })

  if (res.status === 204) {
    return null
  }

  const contentType = res.headers.get('content-type') || ''
  const isJson = contentType.includes('json')
  const data = isJson ? await res.json().catch(() => null) : await res.text().catch(() => '')

  if (!res.ok) {
    const isAuthEndpoint = path.includes('/login') || path.includes('/setup') || path.includes('/verify-setup-token')
    if (res.status === 401 && !isAuthEndpoint) {
      saveSession(null)
      window.dispatchEvent(new CustomEvent('mobyguard:unauthorized'))
    }
    const detail = data?.detail || data?.title || (typeof data === 'string' && data) || `HTTP ${res.status}`
    const error = new Error(formatErrorMessage(detail))
    error.status = res.status
    throw error
  }

  return data
}

export const api = {
  get: (path) => request('GET', path),
  post: (path, body) => request('POST', path, body),
  put: (path, body) => request('PUT', path, body),
  del: (path) => request('DELETE', path)
}

export function formatBytes(bytes) {
  if (!bytes || bytes <= 0) return '0 B'
  const units = ['B', 'KB', 'MB', 'GB', 'TB']
  const i = Math.floor(Math.log(bytes) / Math.log(1024))
  return `${(bytes / Math.pow(1024, i)).toFixed(i === 0 ? 0 : 1)} ${units[i]}`
}

const compactNumber = new Intl.NumberFormat(undefined, { notation: 'compact', maximumFractionDigits: 1 })

export function formatCount(n) {
  return compactNumber.format(n || 0)
}

export const PULL_COUNT_HINT =
  'Image downloads, counted like Docker Hub: one per GET of the image manifest. ' +
  'A pull that finds the image already up to date, and update checks, are not counted.'

// Always numbers: "last week" or "yesterday" would be calendar words, wrong for a build 13 days or 40 hours ago.
const relativeTime = new Intl.RelativeTimeFormat(undefined, { numeric: 'always' })
const AGE_UNITS = [
  ['year', 365 * 86400],
  ['month', 30 * 86400],
  ['week', 7 * 86400],
  ['day', 86400],
  ['hour', 3600],
  ['minute', 60]
]

// How long ago, like "3 days ago", in the browser's language. Under a minute reads as one minute.
export function formatAge(iso, now = Date.now()) {
  const seconds = (new Date(iso).getTime() - now) / 1000
  const [unit, size] = AGE_UNITS.find(([, size]) => Math.abs(seconds) >= size) ?? AGE_UNITS.at(-1)
  return relativeTime.format(Math.trunc(seconds / size) || (seconds > 0 ? 1 : -1), unit)
}

// Dates read like "12 Dec 2026, 06:38" in the browser's language; the audit log adds seconds.
export function formatDate(iso, { seconds = false } = {}) {
  if (!iso) return '—'
  const d = new Date(iso)
  if (isNaN(d.getTime()) || d.getFullYear() <= 1971) return 'Never'
  return d.toLocaleString(undefined, { dateStyle: 'medium', timeStyle: seconds ? 'medium' : 'short' })
}
