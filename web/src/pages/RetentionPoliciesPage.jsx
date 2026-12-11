import { useEffect, useRef, useState } from 'react'
import { api, formatDate, formatErrorMessage } from '../api'
import Icon from '../components/Icon'

export default function RetentionPoliciesPage({ notify }) {
  const [policies, setPolicies] = useState([])
  const [loading, setLoading] = useState(true)

  const [searchBy, setSearchBy] = useState('0')
  const [filterValue, setFilterValue] = useState('')

  const [modalOpen, setModalOpen] = useState(false)
  const [editingPolicy, setEditingPolicy] = useState(null)

  const [name, setName] = useState('')
  const [repositoryPattern, setRepositoryPattern] = useState('*')
  const [keepLastCount, setKeepLastCount] = useState('10')
  const [maxAgeDays, setMaxAgeDays] = useState('')
  const [protectedTagPatterns, setProtectedTagPatterns] = useState('latest,prod*,v*')
  const [runIntervalHours, setRunIntervalHours] = useState('24')
  const [isEnabled, setIsEnabled] = useState(true)
  const [saving, setSaving] = useState(false)

  const [runningId, setRunningId] = useState(null)
  const [runProgress, setRunProgress] = useState(null)
  const [executionReport, setExecutionReport] = useState(null)
  const mounted = useRef(true)

  async function loadPolicies() {
    setLoading(true)
    try {
      const res = await api.get('/api/v1/RetentionPolicy')
      setPolicies(res || [])
    } catch (err) {
      notify(err.message, 'err')
    } finally {
      setLoading(false)
    }
  }

  useEffect(() => {
    mounted.current = true
    loadPolicies()
    resumeRunningRun()
    return () => {
      mounted.current = false
    }
  }, [])

  // Runs continue on the server after the page is left or reloaded: pick up one that is still going.
  async function resumeRunningRun() {
    try {
      const runs = await api.get('/api/v1/RetentionPolicy/runs')
      const running = (runs || []).find((r) => r.status === 'Running')
      if (running) await followRun(running)
    } catch {
      // The list of runs is a convenience; the policies table still loads without it.
    }
  }

  // The server answers "Run Now" at once and runs the policy in the background; poll until it has finished.
  async function waitForRun(run) {
    let current = run
    while (current.status === 'Running') {
      if (!mounted.current) return null
      setRunProgress({ processed: current.repositoriesProcessed, total: current.repositoriesTotal })
      await new Promise((resolve) => setTimeout(resolve, 1000))
      current = await api.get(`/api/v1/RetentionPolicy/runs/${current.runId}`)
    }
    return current
  }

  async function followRun(run) {
    setRunningId(run.policyId)
    try {
      const finished = await waitForRun(run)
      if (!finished || !mounted.current) return
      if (finished.status === 'Failed') {
        throw new Error(formatErrorMessage(finished.error))
      }
      const report = finished.result
      setExecutionReport(report)
      const problems = report.skippedRepositoriesCount + report.failedDeletionsCount
      if (!report.dryRun) {
        notify(
          `Executed "${report.policyName}": deleted ${report.deletedDigestsCount} image(s) (${report.deletedTagsCount} tag(s))` +
            (problems > 0 ? `, ${problems} problem(s) — see the report.` : '.'),
          problems > 0 ? 'err' : 'ok'
        )
        await loadPolicies()
      }
    } catch (err) {
      if (mounted.current) notify(err.message, 'err')
    } finally {
      if (mounted.current) {
        setRunningId(null)
        setRunProgress(null)
      }
    }
  }

  useEffect(() => {
    if (!modalOpen && !executionReport) return
    function onKeyDown(e) {
      if (e.key === 'Escape') {
        if (executionReport) setExecutionReport(null)
        else setModalOpen(false)
      }
    }
    window.addEventListener('keydown', onKeyDown)
    return () => window.removeEventListener('keydown', onKeyDown)
  }, [modalOpen, executionReport])

  function openCreateModal() {
    setEditingPolicy(null)
    setName('')
    setRepositoryPattern('*')
    setKeepLastCount('10')
    setMaxAgeDays('')
    setProtectedTagPatterns('latest,prod*,v*')
    setRunIntervalHours('24')
    setIsEnabled(true)
    setModalOpen(true)
  }

  function openEditModal(policy) {
    setEditingPolicy(policy)
    setName(policy.name)
    setRepositoryPattern(policy.repositoryPattern)
    setKeepLastCount(policy.keepLastCount != null ? String(policy.keepLastCount) : '')
    setMaxAgeDays(policy.maxAgeDays != null ? String(policy.maxAgeDays) : '')
    setProtectedTagPatterns(policy.protectedTagPatterns || '')
    setRunIntervalHours(policy.runIntervalHours != null ? String(policy.runIntervalHours) : '')
    setIsEnabled(policy.isEnabled)
    setModalOpen(true)
  }

  async function handleSavePolicy(e) {
    e.preventDefault()
    setSaving(true)
    try {
      const payload = {
        name: name.trim(),
        repositoryPattern: repositoryPattern.trim().toLowerCase(),
        keepLastCount: keepLastCount !== '' ? Number(keepLastCount) : null,
        maxAgeDays: maxAgeDays !== '' ? Number(maxAgeDays) : null,
        protectedTagPatterns: protectedTagPatterns.trim(),
        runIntervalHours: runIntervalHours !== '' ? Number(runIntervalHours) : null,
        isEnabled
      }

      if (editingPolicy) {
        await api.put(`/api/v1/RetentionPolicy/${editingPolicy.id}`, payload)
        notify(`Retention policy "${payload.name}" updated.`, 'ok')
      } else {
        await api.post('/api/v1/RetentionPolicy', payload)
        notify(`Retention policy "${payload.name}" created.`, 'ok')
      }
      setModalOpen(false)
      await loadPolicies()
    } catch (err) {
      notify(err.message, 'err')
    } finally {
      setSaving(false)
    }
  }

  async function handleDeletePolicy(policy) {
    if (!window.confirm(`Delete retention policy "${policy.name}"?`)) {
      return
    }
    try {
      await api.del(`/api/v1/RetentionPolicy/${policy.id}`)
      notify(`Retention policy "${policy.name}" deleted.`, 'ok')
      await loadPolicies()
    } catch (err) {
      notify(err.message, 'err')
    }
  }

  async function handleRunPolicy(policy, dryRun) {
    if (!dryRun && !window.confirm(`Execute retention policy "${policy.name}" now? Matching expired manifests will be permanently deleted from the registry.`)) {
      return
    }
    setRunningId(policy.id)
    let run
    try {
      run = await api.post(`/api/v1/RetentionPolicy/${policy.id}/run?dryRun=${dryRun}`)
    } catch (err) {
      notify(err.message, 'err')
      setRunningId(null)
      return
    }
    await followRun(run)
  }

  const filteredPolicies = policies.filter((p) => {
    if (searchBy === '0' || !filterValue.trim()) return true
    const val = filterValue.trim().toLowerCase()
    if (searchBy === 'name') return p.name.toLowerCase().includes(val)
    if (searchBy === 'pattern') return p.repositoryPattern.toLowerCase().includes(val)
    if (searchBy === 'status') return (val === 'enabled') === p.isEnabled
    return true
  })

  return (
    <div className="page">
      <div className="page-head">
        <div>
          <h1>Retention Policies</h1>
        </div>
        <button className="primary" onClick={openCreateModal}>
          <Icon name="plus" size={15} />
          New Retention Policy
        </button>
      </div>

      <div className="card filter-bar">
        <form
          className="row"
          onSubmit={(e) => e.preventDefault()}
        >
          <select
            value={searchBy}
            onChange={(e) => {
              setSearchBy(e.target.value)
              setFilterValue('')
            }}
            style={{ width: 195 }}
          >
            <option value="0">All Fields (No Filter)</option>
            <option value="name">By Policy Name</option>
            <option value="pattern">By Repository Pattern</option>
            <option value="status">By Status</option>
          </select>

          {searchBy === 'status' ? (
            <select
              value={filterValue}
              onChange={(e) => setFilterValue(e.target.value)}
              style={{ width: 220 }}
            >
              <option value="">Select status…</option>
              <option value="enabled">Enabled</option>
              <option value="disabled">Disabled</option>
            </select>
          ) : (
            <input
              type="text"
              disabled={searchBy === '0'}
              placeholder={searchBy === '0' ? 'Select a filter field first…' : 'Enter search value…'}
              value={filterValue}
              onChange={(e) => setFilterValue(e.target.value)}
              style={{ width: 260 }}
            />
          )}

          {searchBy !== '0' && (
            <button
              type="button"
              className="ghost"
              onClick={() => {
                setSearchBy('0')
                setFilterValue('')
              }}
            >
              Clear
            </button>
          )}
        </form>
      </div>

      <div className="card tight">
        <div className="table-wrap">
          <table>
            <thead>
              <tr>
                <th>ID</th>
                <th>Policy Name</th>
                <th>Repo Pattern</th>
                <th>Retention Rules</th>
                <th>Protected Tags</th>
                <th>Schedule</th>
                <th>Status</th>
                <th>Last Run</th>
                <th className="num">Actions</th>
              </tr>
            </thead>
            <tbody>
              {loading ? (
                <tr>
                  <td colSpan={9} className="empty">
                    <span className="spin" /> Loading retention policies…
                  </td>
                </tr>
              ) : filteredPolicies.length === 0 ? (
                <tr>
                  <td colSpan={9} className="empty">
                    No retention policies found.
                  </td>
                </tr>
              ) : (
                filteredPolicies.map((p) => (
                  <tr key={p.id}>
                    <td className="mono muted">#{p.id}</td>
                    <td><b>{p.name}</b></td>
                    <td><code>{p.repositoryPattern}</code></td>
                    <td>
                      <div className="row" style={{ gap: 6 }}>
                        {p.keepLastCount != null && (
                          <span className="badge info">Keep last {p.keepLastCount} {p.keepLastCount === 1 ? 'image' : 'images'}</span>
                        )}
                        {p.maxAgeDays != null && (
                          <span className="badge accent">Max age {p.maxAgeDays}d</span>
                        )}
                      </div>
                    </td>
                    <td>
                      {p.protectedTagPatterns ? (
                        <code>{p.protectedTagPatterns}</code>
                      ) : (
                        <span className="muted">None</span>
                      )}
                    </td>
                    <td>
                      {p.runIntervalHours ? (
                        <div style={{ display: 'grid', gap: 4, justifyItems: 'start' }}>
                        <span className="badge purple">
                          {p.runIntervalHours === 1
                            ? 'Hourly'
                            : p.runIntervalHours === 24
                              ? 'Daily'
                              : p.runIntervalHours === 168
                                ? 'Weekly'
                                : p.runIntervalHours === 720
                                  ? 'Monthly'
                                  : `Every ${p.runIntervalHours}h`}
                        </span>
                        <span className="muted" style={{ fontSize: 12 }}>
                          {p.isEnabled && p.nextRunAt ? `Next: ${formatDate(p.nextRunAt)}` : 'Paused while disabled'}
                        </span>
                        </div>
                      ) : (
                        <span className="muted">Manual Only</span>
                      )}
                    </td>
                    <td>
                      <span className={`badge ${p.isEnabled ? 'ok' : 'err'}`}>
                        {p.isEnabled ? 'Enabled' : 'Disabled'}
                      </span>
                    </td>
                    <td className="muted">
                      {p.lastRunAt ? (
                        <span>{formatDate(p.lastRunAt)} ({p.lastDeletedTagsCount} deleted)</span>
                      ) : (
                        'Never'
                      )}
                    </td>
                    <td className="num">
                      <div className="actions">
                        <button
                          className="sm"
                          disabled={runningId === p.id}
                          title="Dry-Run Preview (no deletions)"
                          onClick={() => handleRunPolicy(p, true)}
                        >
                          {runningId === p.id ? (
                            <>
                              <span className="spin" />
                              {runProgress?.total > 0 && ` ${runProgress.processed}/${runProgress.total}`}
                            </>
                          ) : (
                            'Dry-Run'
                          )}
                        </button>
                        <button
                          className="primary sm"
                          disabled={runningId === p.id}
                          title="Execute retention policy now"
                          onClick={() => handleRunPolicy(p, false)}
                        >
                          Run Now
                        </button>
                        <button className="sm" onClick={() => openEditModal(p)}>
                          <Icon name="edit" size={13} /> Edit
                        </button>
                        <button className="danger sm" aria-label={`Delete policy ${p.name}`} onClick={() => handleDeletePolicy(p)}>
                          <Icon name="trash" size={13} />
                        </button>
                      </div>
                    </td>
                  </tr>
                ))
              )}
            </tbody>
          </table>
        </div>
      </div>

      {modalOpen && (
        <div className="modal-backdrop" onClick={() => setModalOpen(false)}>
          <form className="modal" role="dialog" aria-modal="true" onClick={(e) => e.stopPropagation()} onSubmit={handleSavePolicy}>
            <div className="modal-head">
              <h2>{editingPolicy ? `Edit Policy: ${editingPolicy.name}` : 'Create Retention Policy'}</h2>
              <button type="button" className="ghost icon-btn sm" aria-label="Close modal" onClick={() => setModalOpen(false)}>
                <Icon name="close" size={15} />
              </button>
            </div>

            <label className="field">
              Policy Name
              <input
                type="text"
                required
                autoFocus
                value={name}
                onChange={(e) => setName(e.target.value)}
                placeholder="CI Ephemeral Tag Cleanup"
              />
            </label>

            <label className="field">
              Repository Pattern
              <input
                type="text"
                required
                value={repositoryPattern}
                onChange={(e) => setRepositoryPattern(e.target.value)}
                placeholder="*, ci/*, or team-a/backend"
              />
              <span className="field-hint">
                Use <code>*</code> for all repositories, <code>namespace/*</code> for a namespace, or an exact repository name.
              </span>
            </label>

            <div className="form-grid-2">
              <label className="field">
                Keep Last N Images (Optional)
                <input
                  type="number"
                  min={1}
                  value={keepLastCount}
                  onChange={(e) => setKeepLastCount(e.target.value)}
                  placeholder="e.g. 10"
                />
                <span className="field-hint">
                  Always keep the newest N images per repository. An image counts once however many tags it has;
                  protected images do not use up a slot.
                </span>
              </label>

              <label className="field">
                Max Age in Days (Optional)
                <input
                  type="number"
                  min={1}
                  value={maxAgeDays}
                  onChange={(e) => setMaxAgeDays(e.target.value)}
                  placeholder="e.g. 30"
                />
                <span className="field-hint">
                  Delete non-protected images older than X days. With Keep Last set, the newest N are kept even when older.
                </span>
              </label>
            </div>
            <span className="field-hint">
              Ages come from the image's build date. Images without a real one (no date, or the 1970/1980 placeholder
              written by reproducible builds such as Jib, ko or Buildpacks) are never deleted automatically.
            </span>

            <label className="field">
              Protected Tag Patterns
              <input
                type="text"
                value={protectedTagPatterns}
                onChange={(e) => setProtectedTagPatterns(e.target.value)}
                placeholder="latest,prod*,v*"
              />
              <span className="field-hint">
                Images with a tag matching any of these patterns are never deleted. Separate patterns with commas or
                spaces; <code>*</code> matches any run of characters and <code>?</code> exactly one, ignoring case.
              </span>
            </label>

            <label className="field">
              Automatic Execution Schedule
              <select
                value={runIntervalHours}
                onChange={(e) => setRunIntervalHours(e.target.value)}
              >
                <option value="">Manual Only (Run on-demand)</option>
                <option value="1">Hourly</option>
                <option value="24">Daily</option>
                <option value="168">Weekly</option>
                <option value="720">Monthly</option>
              </select>
            </label>

            <label className="row" style={{ gap: 8, cursor: 'pointer' }}>
              <input
                type="checkbox"
                checked={isEnabled}
                onChange={(e) => setIsEnabled(e.target.checked)}
                style={{ width: 16, height: 16 }}
              />
              <span>Policy is Enabled</span>
            </label>

            <div className="modal-foot">
              <button type="button" className="ghost" onClick={() => setModalOpen(false)}>
                Cancel
              </button>
              <button type="submit" className="primary" disabled={saving}>
                {saving ? <span className="spin" /> : (editingPolicy ? 'Save Changes' : 'Create Policy')}
              </button>
            </div>
          </form>
        </div>
      )}

      {executionReport && (
        <div className="modal-backdrop" onClick={() => setExecutionReport(null)}>
          <div
            className="modal"
            role="dialog"
            aria-modal="true"
            style={{ maxWidth: 780, width: '95%' }}
            onClick={(e) => e.stopPropagation()}
          >
            <div className="modal-head">
              <h2>
                {executionReport.dryRun ? 'Dry-Run Preview' : 'Execution Report'}: {executionReport.policyName}
              </h2>
              <button type="button" className="ghost icon-btn sm" aria-label="Close modal" onClick={() => setExecutionReport(null)}>
                <Icon name="close" size={15} />
              </button>
            </div>

            <div className="row" style={{ gap: 8, flexWrap: 'wrap' }}>
              <span className="badge info">Matched Repos: {executionReport.matchedRepositoriesCount}</span>
              <span className="badge info">Evaluated Tags: {executionReport.evaluatedTagsCount}</span>
              <span className="badge ok">Protected Tags: {executionReport.protectedTagsCount}</span>
              <span className="badge err">
                {executionReport.dryRun ? 'Would Delete' : 'Deleted'}: {executionReport.deletedDigestsCount} image(s) ({executionReport.deletedTagsCount} tag(s))
              </span>
              {executionReport.skippedSharedDigestTagsCount > 0 && (
                <span className="badge accent">
                  Skipped (Shared Digest): {executionReport.skippedSharedDigestTagsCount}
                </span>
              )}
              {executionReport.skippedRepositoriesCount > 0 && (
                <span className="badge warn">
                  Skipped Repos (registry errors): {executionReport.skippedRepositoriesCount}
                </span>
              )}
              {executionReport.failedDeletionsCount > 0 && (
                <span className="badge warn">
                  Failed Deletions: {executionReport.failedDeletionsCount}
                </span>
              )}
            </div>

            {executionReport.skippedRepositoriesCount > 0 && (
              <p className="muted" style={{ fontSize: 13, margin: 0 }}>
                Some tags could not be read from the registry. Those repositories were left untouched, because deleting
                without a complete picture could remove protected or recent tags that share an image. Run the policy
                again once the registry is healthy.
              </p>
            )}

            <div className="table-wrap" style={{ maxHeight: 340, overflowY: 'auto', border: '1px solid var(--border)', borderRadius: 'var(--r-sm)' }}>
              <table>
                <thead>
                  <tr>
                    <th>Repository:Tag</th>
                    <th>Digest</th>
                    <th>Created</th>
                    <th>Outcome</th>
                    <th>Reason</th>
                  </tr>
                </thead>
                <tbody>
                  {executionReport.items?.length === 0 ? (
                    <tr>
                      <td colSpan={5} className="empty">No tags evaluated.</td>
                    </tr>
                  ) : (
                    executionReport.items.map((item, idx) => (
                      <tr key={idx}>
                        <td><code>{item.tag ? `${item.repository}:${item.tag}` : item.repository}</code></td>
                        <td className="mono muted">{item.digest ? `${item.digest.slice(0, 19)}…` : '—'}</td>
                        <td className="muted">{formatDate(item.createdAt)}</td>
                        <td>
                          <span className={`badge ${
                            item.action === 'Deleted' || item.action === 'WouldDelete'
                              ? 'err'
                              : item.action === 'Error'
                                ? 'warn'
                                : item.action === 'SkippedSharedDigest'
                                ? 'accent'
                                : 'ok'
                          }`}>
                            {item.action}
                          </span>
                        </td>
                        <td className="muted" style={{ fontSize: 12 }}>{item.reason}</td>
                      </tr>
                    ))
                  )}
                </tbody>
              </table>
            </div>

            <div className="modal-foot">
              <button type="button" className="ghost" onClick={() => setExecutionReport(null)}>
                Close
              </button>
              {executionReport.dryRun && executionReport.deletedTagsCount > 0 && (
                <button
                  type="button"
                  className="primary"
                  onClick={() => {
                    const target = policies.find((p) => p.id === executionReport.policyId)
                    setExecutionReport(null)
                    if (target) {
                      handleRunPolicy(target, false)
                    }
                  }}
                >
                  Execute Policy Now
                </button>
              )}
            </div>
          </div>
        </div>
      )}
    </div>
  )
}
