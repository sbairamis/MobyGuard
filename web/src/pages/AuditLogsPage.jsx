import { useState } from 'react'
import { formatDate } from '../api'
import FilterBar from '../components/FilterBar'
import Icon from '../components/Icon'
import Pagination from '../components/Pagination'
import { useApiQuery } from '../hooks/useApiQuery'

const PAGE_SIZE = 20

const FILTER_FIELDS = [
  { value: '1', label: 'Who', placeholder: 'Username contains…' },
  { value: '2', label: 'Repository', placeholder: 'Repository contains…' },
  { value: '4', label: 'Event', optionsPlaceholder: 'Any event' },
  { value: '7', label: 'Target', placeholder: 'Target contains…' },
  { value: '9', label: 'User ID', placeholder: 'A user ID, like 4' },
  { value: '3', label: 'Actions', placeholder: 'pull, push or delete' },
  { value: '8', label: 'Details', placeholder: 'Details contain…' },
  { value: '5', label: 'Client IP', placeholder: 'Address contains…' }
]

const NO_FILTER = { page: 1, searchBy: '1', value: '' }

// "Manifest_Pushed" reads as "Manifest pushed".
function eventName(code) {
  if (!code) return '—'
  const words = code.replace(/_/g, ' ').toLowerCase()
  return words.charAt(0).toUpperCase() + words.slice(1)
}

function eventTone(code) {
  if (code?.endsWith('_Deleted') || code?.endsWith('_Failed')) return 'err'
  if (code?.startsWith('Password_')) return 'warn'
  if (['Token_Issued', 'Manifest_Pulled', 'Webhook_Tested', 'Login_Succeeded'].includes(code)) return 'info'
  return 'ok'
}

export default function AuditLogsPage({ notify }) {
  // The search as edited in the bar, and the one the table shows (applied on Search).
  const [searchBy, setSearchBy] = useState('1')
  const [valueStr, setValueStr] = useState('')
  const [query, setQuery] = useState(NO_FILTER)

  const filtersQuery = useApiQuery('/api/v1/AuditLog/filters')
  const descriptions = Object.keys(filtersQuery.data?.valuesStr?.description || {})
  const filterFields = FILTER_FIELDS.map((f) =>
    f.value === '4' ? { ...f, options: descriptions.map((d) => ({ value: d, label: eventName(d) })) } : f
  )

  // A field is sent only with a value: an empty search shows everything.
  const searchValue = query.value.trim()
  const params = new URLSearchParams({
    PageNumber: String(query.page),
    PageSize: String(PAGE_SIZE),
    SearchBy: searchValue ? query.searchBy : '0'
  })
  if (searchValue) {
    params.set('ValueStr', searchValue)
  }

  const logsQuery = useApiQuery(`/api/v1/AuditLog?${params}`, { onError: (err) => notify(err.message, 'err') })
  const page = logsQuery.data ?? logsQuery.previousData
  const logs = page?.data || []
  const totalRecords = page?.totalRecords || 0
  const loading = logsQuery.loading

  return (
    <div className="page">
      <div className="page-head">
        <div>
          <h1>Audit log</h1>
          <p className="sub">Every sign-in, push, pull, delete and change, newest first.</p>
        </div>
        <button onClick={logsQuery.reload} disabled={loading}>
          <Icon name="refresh" size={15} />
          Refresh
        </button>
      </div>

      <FilterBar
        fields={filterFields}
        field={searchBy}
        value={valueStr}
        onChange={(field, value) => {
          setSearchBy(field)
          setValueStr(value)
        }}
        onSearch={() => {
          setQuery({ page: 1, searchBy, value: valueStr })
          logsQuery.reload()
        }}
        onClear={() => {
          setValueStr('')
          setQuery({ ...NO_FILTER, searchBy })
        }}
      />

      <div className="card tight">
        <div className="table-wrap stackable wide">
          <table>
            <thead>
              <tr>
                <th>When</th>
                <th>Event</th>
                <th>Who</th>
                <th>What</th>
                <th>Details</th>
              </tr>
            </thead>
            <tbody>
              {loading && !logs.length ? (
                <tr>
                  <td colSpan={5} className="empty">
                    <span className="spin" /> Loading the audit log…
                  </td>
                </tr>
              ) : logs.length === 0 ? (
                <tr>
                  <td colSpan={5} className="empty">
                    {searchValue ? 'No event matches this search.' : 'Nothing has happened yet.'}
                  </td>
                </tr>
              ) : (
                logs.map((log) => (
                  <tr key={log.id}>
                    <td className="muted nowrap" data-label="When">{formatDate(log.createdAt, { seconds: true })}</td>
                    <td className="nowrap" data-label="Event">
                      <span className={`badge ${eventTone(log.description)}`} title={log.description}>
                        {eventName(log.description)}
                      </span>
                    </td>
                    <td data-label="Who">
                      <div className="cell-title" title={log.actorUserId != null ? `User ID ${log.actorUserId}` : undefined}>
                        {log.username}
                      </div>
                      {log.clientIp && <div className="cell-sub mono">{log.clientIp}</div>}
                    </td>
                    <td data-label="What" className={log.repository || log.target || log.actions ? undefined : 'blank'}>
                      {log.repository && <div><code className="code-sm">{log.repository}</code></div>}
                      {log.target && (
                        <div className={log.repository ? 'cell-sub' : ''} title={log.targetUserId != null ? `User ID ${log.targetUserId}` : undefined}>
                          {log.target}
                        </div>
                      )}
                      {log.actions && <div className="cell-sub">{log.actions.split(',').map((a) => a.trim()).join(', ')}</div>}
                      {!log.repository && !log.target && !log.actions && <span className="dim">—</span>}
                    </td>
                    <td className={`muted small${log.details ? '' : ' blank'}`} data-label="Details">{log.details || '—'}</td>
                  </tr>
                ))
              )}
            </tbody>
          </table>
        </div>

        <Pagination
          page={query.page}
          pageSize={PAGE_SIZE}
          total={totalRecords}
          noun="events"
          onPageChange={(next) => setQuery((q) => ({ ...q, page: next }))}
        />
      </div>
    </div>
  )
}
