import { useState } from 'react'
import { formatDate } from '../api'
import FilterBar from '../components/FilterBar'
import Icon from '../components/Icon'
import Pagination from '../components/Pagination'
import { useApiQuery } from '../hooks/useApiQuery'

const PAGE_SIZE = 20

const FILTER_FIELDS = [
  { value: '1', label: 'By Actor' },
  { value: '7', label: 'By Target' },
  { value: '9', label: 'By User ID', placeholder: 'Enter numeric user ID…' },
  { value: '2', label: 'By Repository' },
  { value: '3', label: 'By Actions' },
  { value: '4', label: 'By Event Type', optionsPlaceholder: 'Select event type…' },
  { value: '8', label: 'By Details' },
  { value: '5', label: 'By Client IP' }
]

const NO_FILTER = { page: 1, searchBy: '0', value: '' }

export default function AuditLogsPage({ notify }) {
  // The filter as edited in the bar, and the one the table shows (applied on Search).
  const [searchBy, setSearchBy] = useState('0')
  const [valueStr, setValueStr] = useState('')
  const [query, setQuery] = useState(NO_FILTER)

  const filtersQuery = useApiQuery('/api/v1/AuditLog/filters')
  const descriptions = Object.keys(filtersQuery.data?.valuesStr?.description || {})
  const filterFields = FILTER_FIELDS.map((f) =>
    f.value === '4' ? { ...f, options: descriptions.map((d) => ({ value: d, label: d })) } : f
  )

  const params = new URLSearchParams({
    PageNumber: String(query.page),
    PageSize: String(PAGE_SIZE),
    SearchBy: query.searchBy
  })
  if (query.value.trim()) {
    params.set('ValueStr', query.value.trim())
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
          <h1>Audit Logs</h1>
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
          setSearchBy('0')
          setValueStr('')
          setQuery(NO_FILTER)
        }}
      />

      <div className="card tight">
        <div className="table-wrap">
          <table>
            <thead>
              <tr>
                <th>ID</th>
                <th>Event</th>
                <th>Actor</th>
                <th>Target</th>
                <th>Repository / Scope</th>
                <th>Actions</th>
                <th>Details</th>
                <th>Client IP</th>
                <th>Timestamp</th>
              </tr>
            </thead>
            <tbody>
              {loading ? (
                <tr>
                  <td colSpan={9} className="empty">
                    <span className="spin" /> Loading audit logs…
                  </td>
                </tr>
              ) : logs.length === 0 ? (
                <tr>
                  <td colSpan={9} className="empty">No matching audit logs found.</td>
                </tr>
              ) : (
                logs.map((log) => (
                  <tr key={log.id}>
                    <td className="mono muted">#{log.id}</td>
                    <td>
                      <span className={`badge ${
                        log.description?.endsWith('_Deleted')
                          ? 'err'
                          : log.description?.startsWith('Password_')
                            ? 'warn'
                            : log.description === 'Token_Issued'
                              || log.description === 'Manifest_Pulled'
                              || log.description === 'Webhook_Tested'
                              || log.description === 'Login_Succeeded'
                              ? 'info'
                              : 'ok'
                      }`}>
                        {log.description}
                      </span>
                    </td>
                    <td>
                      <b>{log.username}</b>
                      {log.actorUserId != null && <span className="mono muted"> #{log.actorUserId}</span>}
                    </td>
                    <td>
                      {log.target ? <code>{log.target}</code> : '—'}
                      {log.targetUserId != null && <span className="mono muted"> #{log.targetUserId}</span>}
                    </td>
                    <td>{log.repository ? <code>{log.repository}</code> : '—'}</td>
                    <td>
                      {log.actions ? <span className="badge accent">{log.actions}</span> : '—'}
                    </td>
                    <td className="muted">{log.details || '—'}</td>
                    <td className="mono muted">{log.clientIp || '—'}</td>
                    <td className="muted">{formatDate(log.createdAt)}</td>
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
