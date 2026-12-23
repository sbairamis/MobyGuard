import { useState } from 'react'
import { formatDate } from '../api'
import { eventActions, eventName, parseDetails, shortDigests, shortReference } from '../auditText'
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

function eventTone(code) {
  if (code?.endsWith('_Deleted') || code?.endsWith('_Failed')) return 'err'
  if (code?.startsWith('Password_')) return 'warn'
  if (['Token_Issued', 'Manifest_Pulled', 'Webhook_Tested', 'Login_Succeeded'].includes(code)) return 'info'
  return 'ok'
}

// An event's details as labelled values, or as stored when they are not in the usual "field: value; …" form.
function Details({ text }) {
  const fields = parseDetails(text)
  if (!fields) {
    const short = shortDigests(text)
    return <span title={short !== text ? text : undefined}>{short}</span>
  }
  return (
    <dl className="audit-details">
      {fields.map((f, i) => (
        <div key={i}>
          <dt>{f.label}:</dt>
          <dd>
            {f.value ?? (
              <>
                {f.before} <span aria-hidden="true">→</span>
                <span className="visually-hidden">changed to</span> {f.after}
              </>
            )}
          </dd>
        </div>
      ))}
    </dl>
  )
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

  // The export takes the search the table shows, without its paging.
  const exportParams = new URLSearchParams(params)
  exportParams.delete('PageNumber')
  exportParams.delete('PageSize')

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
        </div>
        <div className="head-actions">
          <a className="btn" href={`/api/v1/AuditLog/export?${exportParams}`} download>
            <Icon name="download" size={15} />
            Export CSV
          </a>
          <button onClick={logsQuery.reload} disabled={loading}>
            <Icon name="refresh" size={15} />
            Refresh
          </button>
        </div>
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
                <th className="audit-what">What</th>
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
                logs.map((log) => {
                  const reference = shortReference(log.repository)
                  const actions = eventActions(log.description, log.actions)
                  return (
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
                      <td data-label="What" className={reference || log.target || actions ? undefined : 'blank'}>
                        {reference && (
                          <div>
                            <code className="code-sm" title={reference !== log.repository ? log.repository : undefined}>{reference}</code>
                            {actions && <span className="cell-sub"> {actions}</span>}
                          </div>
                        )}
                        {log.target && (
                          <div className={reference ? 'cell-sub' : ''} title={log.targetUserId != null ? `User ID ${log.targetUserId}` : undefined}>
                            {log.target}
                          </div>
                        )}
                        {!reference && actions && <div className="cell-sub">{actions}</div>}
                        {!reference && !log.target && !actions && <span className="dim">—</span>}
                      </td>
                      <td className={`small${log.details ? '' : ' muted blank'}`} data-label="Details">
                        {log.details ? <Details text={log.details} /> : '—'}
                      </td>
                    </tr>
                  )
                })
              )}
            </tbody>
          </table>
        </div>

        <Pagination
          page={query.page}
          pageSize={PAGE_SIZE}
          total={totalRecords}
          noun={['event', 'events']}
          onPageChange={(next) => setQuery((q) => ({ ...q, page: next }))}
        />
      </div>
    </div>
  )
}
