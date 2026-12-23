const STORAGE_KEY = 'mobyguard_session'

const ERROR_MESSAGES = {
  _invalidCredentials: 'Wrong username or password.',
  _userIsInactive: 'This account is disabled. An admin can enable it again.',
  _serviceAccountCannotLogin: 'Service accounts cannot sign in here. Use them with docker login.',
  _tooManyRequests: 'Too many failed sign-ins. Wait a moment and try again: each failure makes the wait longer, up to 30 minutes.',
  _userNotFound: 'This account no longer exists. Refresh the list.',
  _userAlreadyExists: 'An account with this username already exists.',
  _invalidUserDescription: 'The description can have at most 500 characters.',
  _invalidUsername: 'Use 2 to 64 characters for the username: letters, digits, dots, underscores and hyphens, starting with a letter or a digit.',
  _cannotDeleteYourself: 'You cannot delete your own account.',
  _cannotChangeOwnTypeOrStatus: 'You cannot change your own role or disable your own account.',
  _cannotModifyRootAdmin: 'No other admin can change, disable or delete the first admin.',
  _invalidCurrentPassword: 'Your current password is incorrect.',
  _passwordPolicyViolation: 'Use 8 to 64 characters with upper- and lowercase letters, a number and a symbol, and no spaces.',
  _passwordBlacklisted: 'This password is too common, or it contains the username. Choose another one.',
  _userTypeNotFound: 'This role no longer exists.',
  _userTypeAlreadyExists: 'This role already exists.',
  _cannotDeleteSystemUserType: 'The built-in roles (Admin, User and Service) cannot be changed or deleted.',
  _userTypeInUse: 'Some accounts still have this role, so it cannot be deleted.',
  _repositoryPermissionNotFound: 'This access policy no longer exists. Refresh the list.',
  _repositoryPermissionAlreadyExists: 'An access policy for this account and these repositories already exists. Edit that one instead.',
  _invalidRepositoryPattern: 'Use *, namespace/*, or a lowercase repository name such as team-a/app.',
  _invalidRepositoryName: 'This is not a repository name. Use lowercase letters, digits and . _ - /, such as team-a/app.',
  _invalidManifestReference: 'This is not a tag or a digest.',
  _invalidTokenService: 'Invalid registry token service audience.',
  _invalidUsernamePattern: 'End the username pattern with *, such as rpi-* or device_*.',
  _noPermissionActionsSelected: 'Select at least one of pull, push and delete.',
  _setupAlreadyCompleted: 'Setup is already done. Sign in instead.',
  _invalidSetupToken: 'This setup token is not valid. The current one is in the MobyGuard container log.',
  _registryRepositoryAccessDenied: 'Your access policies do not allow this in this repository.',
  _tooManyPinnedRepositories: 'You can pin up to 100 repositories. Unpin one to pin another.',
  _registryManifestNotFound: 'This tag or image is no longer in the registry. Refresh to see what is there now.',
  _registryUpstreamError: 'MobyGuard could not reach the registry, or the registry refused its token. Check REGISTRY_URL in .env (RegistryTokenOptions:RegistryUrl without Docker Compose) and the REGISTRY_AUTH_TOKEN settings of the registry.',
  _retentionPolicyNotFound: 'This retention policy no longer exists. Refresh the list.',
  _retentionPolicyAlreadyExists: 'A retention policy with this name already exists.',
  _retentionRunInProgress: 'Another retention run is deleting images right now. Try again when it has finished.',
  _retentionRunNotFound: 'That retention run is no longer available. Its result is in the audit log.',
  _invalidRetentionPolicyRule: 'Give the policy a name, and set Keep the newest or Delete after (days) to 1 or more.',
  _invalidProtectedTagPattern: 'Protected tags can use letters, digits, _ . - and the wildcards * and ?, separated by commas or spaces.',
  _invalidCountedTagPattern: 'Tags to count, or not to count, can use letters, digits, _ . - and the wildcards * and ?, separated by commas or spaces.',
  _tagCountingNeedsKeepLast: 'Choosing which tags count needs Keep the newest. Set it, or leave both tag fields empty.',
  _webhookSubscriptionNotFound: 'This channel no longer exists. Refresh the list.',
  _webhookSubscriptionAlreadyExists: 'A channel with this name already exists.',
  _invalidWebhookSubscription: 'Give the channel a name, pick its app (Slack, Discord or Microsoft Teams), paste its public https:// incoming webhook URL, and pick at least one thing to post about.',
  _csrfValidationFailed: 'This page is out of date. Reload it and try again.',
  _internalServerError: 'MobyGuard ran into an unexpected error. Try again, and check its log if it happens again.'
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

export const TAG_PULL_COUNT_HINT =
  `${PULL_COUNT_HINT} A tag counts the pulls of the image it points to now; ` +
  'a push that moves it to another image starts again at 0, and the earlier pulls stay in the repository total.'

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
