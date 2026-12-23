// The audit log stores events and their details as the server names them. These helpers put them in the words the
// rest of the dashboard uses, so "Webhook_Created" with "provider: Slack" reads as "Channel added" with "App: Slack".
// Older entries are stored the same way, so they read the same.

const EVENT_NAMES = {
  User_Created: 'Account created',
  User_Updated: 'Account changed',
  User_Deleted: 'Account deleted',
  Password_Changed: 'Password changed',
  Password_Reset: 'Password reset',
  Login_Succeeded: 'Signed in',
  Setup_Completed: 'Setup completed',
  Token_Issued: 'Registry token issued',
  Permission_Created: 'Access policy created',
  Permission_Updated: 'Access policy changed',
  Permission_Deleted: 'Access policy deleted',
  Manifest_Pushed: 'Image pushed',
  Manifest_Pulled: 'Image pulled',
  Manifest_Deleted: 'Image deleted',
  Tag_Deleted: 'Tag deleted',
  Garbage_Collection_Acknowledged: 'Garbage collection marked as done',
  Retention_Policy_Created: 'Retention policy created',
  Retention_Policy_Updated: 'Retention policy changed',
  Retention_Policy_Deleted: 'Retention policy deleted',
  Retention_Policy_Executed: 'Retention policy run',
  Webhook_Created: 'Channel added',
  Webhook_Updated: 'Channel changed',
  Webhook_Deleted: 'Channel removed',
  Webhook_Tested: 'Test message sent',
  Audit_Log_Exported: 'Audit log exported'
}

/** The name of an event; one the dashboard does not know yet reads "Some_Event" as "Some event". */
export function eventName(code) {
  if (!code) return '—'
  if (EVENT_NAMES[code]) return EVENT_NAMES[code]
  const words = code.replace(/_/g, ' ').toLowerCase()
  return words.charAt(0).toUpperCase() + words.slice(1)
}

// The right an event already names: "Image pushed" needs no "push" under it.
const IMPLIED_ACTION = { Manifest_Pushed: 'push', Manifest_Pulled: 'pull', Manifest_Deleted: 'delete', Tag_Deleted: 'delete' }

/** The rights to show for an event, or '' when the event's name already says them. */
export function eventActions(code, actions) {
  const list = (actions || '').split(',').map((a) => a.trim()).filter(Boolean)
  return list.length === 1 && list[0] === IMPLIED_ACTION[code] ? '' : list.join(', ')
}

/** Text with each sha256 digest cut to its first 12 characters. */
export function shortDigests(text) {
  return (text || '').replace(/(sha256:[0-9a-f]{12})[0-9a-f]{52}/g, '$1…')
}

/** A repository reference as shown: without the "repository:" of a token scope, digests cut short. */
export function shortReference(reference) {
  return shortDigests((reference || '').replace(/(^|[\s,])repository:/g, '$1'))
}

const FIELDS = {
  name: 'Name',
  pattern: 'Repositories',
  keepLast: 'Keep the newest',
  countedTags: 'Counted tags',
  uncountedTags: 'Tags not counted',
  maxAgeDays: 'Delete after',
  protected: 'Protected tags',
  intervalHours: 'Runs',
  enabled: 'Enabled',
  events: 'Posts about',
  provider: 'App',
  host: 'Host',
  statusCode: 'HTTP status',
  success: 'Delivered',
  matchedRepositories: 'Repositories',
  deletedTags: 'Tags deleted',
  deletedDigests: 'Images deleted',
  skippedRepositories: 'Repositories skipped',
  failedDeletions: 'Deletions failed',
  username: 'Username',
  role: 'Role',
  isActive: 'Active',
  description: 'Description',
  removedPermissions: 'Access policies removed',
  actions: 'Access',
  service: 'Service',
  command: 'Command',
  search: 'Search by',
  value: 'Search',
  entries: 'Entries'
}

const SEARCHES = {
  none: 'nothing, every entry',
  Username: 'who',
  Repository: 'repository',
  Description: 'event',
  Target: 'target',
  UserId: 'user ID',
  Actions: 'actions',
  Details: 'details',
  ClientIp: 'client IP'
}

const SCHEDULES = { 1: 'every hour', 24: 'every day', 168: 'every week', 720: 'every 30 days' }
const LISTS = new Set(['pattern', 'protected', 'countedTags', 'uncountedTags', 'events', 'actions'])

function formatValue(key, raw) {
  const value = raw.trim()
  if (key === 'intervalHours') return value === '—' || value === '0' ? 'by hand only' : SCHEDULES[value] || `every ${value} hours`
  if (key === 'search') return SEARCHES[value] || value
  if (value === '—') return 'none'
  if (value === 'true') return 'yes'
  if (value === 'false') return 'no'
  if (key === 'maxAgeDays') return `${value} ${value === '1' ? 'day' : 'days'}`
  if (LISTS.has(key)) return value.split(',').map((s) => s.trim()).filter(Boolean).join(', ')
  return value
}

/**
 * Splits details written as "field: value; …" (or "field: before → after; …" for a change) into labelled values.
 * A value that itself contains "; " stays whole. Returns null for details in any other form, to be shown as they are.
 */
export function parseDetails(text) {
  if (!text) return []
  const fields = []
  for (const part of text.split('; ')) {
    const match = /^([a-z][a-zA-Z]*): ([\s\S]*)$/.exec(part)
    if (match) fields.push({ key: match[1], raw: match[2] })
    else if (fields.length) fields[fields.length - 1].raw += `; ${part}`
    else return null
  }
  return fields.map(({ key, raw }) => {
    const label = FIELDS[key] || key
    const change = raw.split(' → ')
    return change.length === 2
      ? { key, label, before: formatValue(key, change[0]), after: formatValue(key, change[1]) }
      : { key, label, value: formatValue(key, raw) }
  })
}
