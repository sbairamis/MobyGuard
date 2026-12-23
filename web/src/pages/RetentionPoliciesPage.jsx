import { useEffect, useEffectEvent, useId, useRef, useState } from 'react'
import { api, formatDate, formatErrorMessage } from '../api'
import EmptyState from '../components/EmptyState'
import Field from '../components/Field'
import FilterBar from '../components/FilterBar'
import Digest from '../components/Digest'
import Icon from '../components/Icon'
import Modal from '../components/Modal'
import RepositoryPatternField, { PatternList } from '../components/RepositoryPatterns'
import { parseRepositoryPatterns, repositoryPatternsProblem } from '../repositoryPatterns'
import { useApiQuery } from '../hooks/useApiQuery'
import { useConfirm } from '../hooks/useConfirm'

const FILTER_FIELDS = [
  { value: 'name', label: 'Name', placeholder: 'Name contains…' },
  { value: 'pattern', label: 'Repository', placeholder: 'Repository pattern contains…' },
  {
    value: 'status',
    label: 'Status',
    optionsPlaceholder: 'Any status',
    options: [
      { value: 'enabled', label: 'Enabled' },
      { value: 'disabled', label: 'Disabled' }
    ]
  }
]

const SCHEDULES = { 1: 'Every hour', 24: 'Every day', 168: 'Every week', 720: 'Every 30 days' }

const OUTCOMES = {
  Deleted: { label: 'Deleted', tone: 'err' },
  WouldDelete: { label: 'Would delete', tone: 'err' },
  Kept: { label: 'Kept', tone: 'ok' },
  SkippedSharedDigest: { label: 'Kept, shared', tone: 'info' },
  Error: { label: 'Failed', tone: 'warn' }
}

function splitPatterns(text) {
  return String(text || '').split(/[\s,]+/).filter(Boolean)
}

function scheduleName(hours) {
  return SCHEDULES[hours] || `Every ${hours} hours`
}

// "Keeps the newest 10 images, deletes others after 90 days" in plain words.
function describeRules(policy) {
  const keep = policy.keepLastCount
  const age = policy.maxAgeDays
  const images = (n) => `${n} ${n === 1 ? 'image' : 'images'}`
  if (keep != null && age != null) return `Older than ${age} days, beyond the newest ${images(keep)}`
  if (keep != null) return `All but the newest ${images(keep)}`
  if (age != null) return `Images older than ${age} days`
  return 'Nothing: no rule set'
}

// Which tags Keep the newest counts, when it counts only some: "Counts v*, not *.rc.*".
function describeCounting(policy) {
  if (policy.keepLastCount == null) return null
  const counted = splitPatterns(policy.countedTagPatterns)
  const uncounted = splitPatterns(policy.uncountedTagPatterns)
  if (!counted.length && !uncounted.length) return null
  const list = (patterns) => <span className="mono">{patterns.join(', ')}</span>
  if (!uncounted.length) return <>Counts {list(counted)}</>
  if (!counted.length) return <>Counts all tags but {list(uncounted)}</>
  return <>Counts {list(counted)}, not {list(uncounted)}</>
}

export default function RetentionPoliciesPage({ notify }) {
  const policiesQuery = useApiQuery('/api/v1/RetentionPolicy', { onError: (err) => notify(err.message, 'err') })
  const policies = (policiesQuery.data ?? policiesQuery.previousData) || []
  const loading = policiesQuery.loading

  const [searchBy, setSearchBy] = useState('name')
  const [filterValue, setFilterValue] = useState('')

  const [modalOpen, setModalOpen] = useState(false)
  const [editingPolicy, setEditingPolicy] = useState(null)

  const countingHintId = useId()
  const [name, setName] = useState('')
  const [repositoryPatterns, setRepositoryPatterns] = useState(['*'])
  const [keepLastCount, setKeepLastCount] = useState('10')
  const [countedTagPatterns, setCountedTagPatterns] = useState('')
  const [uncountedTagPatterns, setUncountedTagPatterns] = useState('')
  const [maxAgeDays, setMaxAgeDays] = useState('')
  const [protectedTagPatterns, setProtectedTagPatterns] = useState('latest,prod*,v*')
  const [runIntervalHours, setRunIntervalHours] = useState('24')
  const [isEnabled, setIsEnabled] = useState(true)
  const [saving, setSaving] = useState(false)
  const [confirm, confirmDialog] = useConfirm()
  const availableRepos = (useApiQuery(modalOpen ? '/api/v1/Registry/repositories' : null).data || [])
    .map((r) => r.name)
    .filter(Boolean)

  const [runningId, setRunningId] = useState(null)
  const [runProgress, setRunProgress] = useState(null)
  const [executionReport, setExecutionReport] = useState(null)
  const mounted = useRef(true)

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
          `“${report.policyName}” ran: ${report.deletedDigestsCount} ${report.deletedDigestsCount === 1 ? 'image' : 'images'} deleted` +
            (problems > 0 ? `, ${problems} ${problems === 1 ? 'problem' : 'problems'}. The report lists them.` : ''),
          problems > 0 ? 'err' : 'ok'
        )
        policiesQuery.reload()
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
    mounted.current = true
    return () => {
      mounted.current = false
    }
  }, [])

  // Runs continue on the server after the page is left or reloaded: pick up one that is still going.
  const resumeRun = useEffectEvent((run) => followRun(run))
  useEffect(() => {
    api.get('/api/v1/RetentionPolicy/runs').then(
      (runs) => {
        const running = (runs || []).find((r) => r.status === 'Running')
        if (running && mounted.current) resumeRun(running)
      },
      () => {
        // The list of runs is a convenience; the policies table still loads without it.
      }
    )
  }, [])

  function openCreateModal() {
    setEditingPolicy(null)
    setName('')
    setRepositoryPatterns(['*'])
    setKeepLastCount('10')
    setCountedTagPatterns('')
    setUncountedTagPatterns('')
    setMaxAgeDays('')
    setProtectedTagPatterns('latest,prod*,v*')
    setRunIntervalHours('24')
    setIsEnabled(true)
    setModalOpen(true)
  }

  function openEditModal(policy) {
    setEditingPolicy(policy)
    setName(policy.name)
    setRepositoryPatterns(parseRepositoryPatterns(policy.repositoryPattern))
    setKeepLastCount(policy.keepLastCount != null ? String(policy.keepLastCount) : '')
    setCountedTagPatterns(policy.countedTagPatterns || '')
    setUncountedTagPatterns(policy.uncountedTagPatterns || '')
    setMaxAgeDays(policy.maxAgeDays != null ? String(policy.maxAgeDays) : '')
    setProtectedTagPatterns(policy.protectedTagPatterns || '')
    setRunIntervalHours(policy.runIntervalHours != null ? String(policy.runIntervalHours) : '')
    setIsEnabled(policy.isEnabled)
    setModalOpen(true)
  }

  async function handleSavePolicy(e) {
    e.preventDefault()
    const problem = repositoryPatternsProblem(repositoryPatterns)
    if (problem) {
      notify(problem, 'err')
      return
    }
    setSaving(true)
    try {
      const payload = {
        name: name.trim(),
        repositoryPattern: repositoryPatterns.join(','),
        keepLastCount: keepLastCount !== '' ? Number(keepLastCount) : null,
        // Only Keep the newest counts tags: without it the patterns are left out, not saved.
        countedTagPatterns: keepLastCount !== '' ? countedTagPatterns.trim() : '',
        uncountedTagPatterns: keepLastCount !== '' ? uncountedTagPatterns.trim() : '',
        maxAgeDays: maxAgeDays !== '' ? Number(maxAgeDays) : null,
        protectedTagPatterns: protectedTagPatterns.trim(),
        runIntervalHours: runIntervalHours !== '' ? Number(runIntervalHours) : null,
        isEnabled
      }

      if (editingPolicy) {
        await api.put(`/api/v1/RetentionPolicy/${editingPolicy.id}`, payload)
        notify(`Changes to “${payload.name}” saved`, 'ok')
      } else {
        await api.post('/api/v1/RetentionPolicy', payload)
        notify(`Retention policy “${payload.name}” created`, 'ok')
      }
      setModalOpen(false)
      policiesQuery.reload()
    } catch (err) {
      notify(err.message, 'err')
    } finally {
      setSaving(false)
    }
  }

  async function handleDeletePolicy(policy) {
    const confirmed = await confirm({
      title: `Delete “${policy.name}”?`,
      message: 'The policy and its schedule are removed. Images in the registry are not changed.',
      confirmLabel: 'Delete policy'
    })
    if (!confirmed) return
    try {
      await api.del(`/api/v1/RetentionPolicy/${policy.id}`)
      notify(`Retention policy “${policy.name}” deleted`, 'ok')
      policiesQuery.reload()
    } catch (err) {
      notify(err.message, 'err')
    }
  }

  async function handleRunPolicy(policy, dryRun) {
    if (!dryRun) {
      const confirmed = await confirm({
        title: `Run “${policy.name}” now?`,
        message: 'Images that match its rules are deleted from the registry for good. Use Preview to see them first.',
        confirmLabel: 'Run now'
      })
      if (!confirmed) return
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
    if (!filterValue.trim()) return true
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
          <h1>Retention policies</h1>
          <p className="sub">Delete old images automatically. Images with a protected tag are always kept.</p>
        </div>
        <button className="primary" onClick={openCreateModal}>
          <Icon name="plus" size={15} />
          New policy
        </button>
      </div>

      {(loading || policies.length > 0) && (
        <FilterBar
          fields={FILTER_FIELDS}
          field={searchBy}
          value={filterValue}
          onChange={(field, value) => {
            setSearchBy(field)
            setFilterValue(value)
          }}
          onClear={() => setFilterValue('')}
        />
      )}

      <div className="card tight">
        <div className="table-wrap stackable wide">
          <table>
            <thead>
              <tr>
                <th>Policy</th>
                <th>What it deletes</th>
                <th>Schedule</th>
                <th>Status</th>
                <th>Last run</th>
                <th className="num"><span className="visually-hidden">Actions</span></th>
              </tr>
            </thead>
            <tbody>
              {loading && !policies.length ? (
                <tr>
                  <td colSpan={6} className="empty">
                    <span className="spin" /> Loading retention policies…
                  </td>
                </tr>
              ) : filteredPolicies.length === 0 ? (
                <tr>
                  <td colSpan={6} className="empty">
                    {policies.length ? (
                      <EmptyState
                        title="No policy matches this search"
                        action={<button type="button" onClick={() => setFilterValue('')}>Clear search</button>}
                      />
                    ) : (
                      <EmptyState
                        title="No retention policies yet"
                        action={
                          <button type="button" className="primary" onClick={openCreateModal}>
                            <Icon name="plus" size={15} />
                            New policy
                          </button>
                        }
                      >
                        Without one, images stay in the registry until someone deletes them.
                      </EmptyState>
                    )}
                  </td>
                </tr>
              ) : (
                filteredPolicies.map((p) => (
                  <tr key={p.id}>
                    <td>
                      <div className="cell-title">{p.name}</div>
                      <div className="cell-sub"><PatternList patterns={parseRepositoryPatterns(p.repositoryPattern)} /></div>
                    </td>
                    <td data-label="What it deletes">
                      <div>{describeRules(p)}</div>
                      {describeCounting(p) && <div className="cell-sub">{describeCounting(p)}</div>}
                      <div className="cell-sub">
                        {p.protectedTagPatterns ? (
                          <>Keeps tags <span className="mono">{splitPatterns(p.protectedTagPatterns).join(', ')}</span></>
                        ) : (
                          'No protected tags'
                        )}
                      </div>
                    </td>
                    <td data-label="Schedule">
                      <div className="schedule-cell">
                        <span>{p.runIntervalHours ? scheduleName(p.runIntervalHours) : 'By hand only'}</span>
                        {p.runIntervalHours > 0 && (
                          <span className="cell-sub">
                            {p.isEnabled && p.nextRunAt ? `Next ${formatDate(p.nextRunAt)}` : 'Paused while disabled'}
                          </span>
                        )}
                      </div>
                    </td>
                    <td data-label="Status">
                      <span className={`status ${p.isEnabled ? 'ok' : 'off'}`}>
                        {p.isEnabled ? 'Enabled' : 'Disabled'}
                      </span>
                    </td>
                    <td className="nowrap" data-label="Last run">
                      {runningId === p.id ? (
                        <span className="inline-status" role="status">
                          <span className="spin" />
                          {runProgress?.total > 0
                            ? `Running, ${runProgress.processed} of ${runProgress.total} repositories`
                            : 'Starting…'}
                        </span>
                      ) : p.lastRunAt ? (
                        <>
                          <div>{formatDate(p.lastRunAt)}</div>
                          <div className="cell-sub">
                            {p.lastDeletedTagsCount} {p.lastDeletedTagsCount === 1 ? 'tag' : 'tags'} deleted
                          </div>
                        </>
                      ) : (
                        <span className="muted">Never</span>
                      )}
                    </td>
                    <td className="num">
                      <div className="actions">
                        <button
                          className="sm"
                          disabled={runningId === p.id}
                          title="See what it would delete, without deleting anything"
                          onClick={() => handleRunPolicy(p, true)}
                        >
                          <Icon name="eye" size={13} /> Preview
                        </button>
                        <button
                          className="sm"
                          disabled={runningId === p.id}
                          title="Delete the images it matches now"
                          onClick={() => handleRunPolicy(p, false)}
                        >
                          <Icon name="play" size={13} /> Run now
                        </button>
                        <button className="ghost icon-btn sm" aria-label={`Edit policy ${p.name}`} title="Edit" onClick={() => openEditModal(p)}>
                          <Icon name="edit" size={14} />
                        </button>
                        <button className="ghost danger icon-btn sm" aria-label={`Delete policy ${p.name}`} title="Delete" onClick={() => handleDeletePolicy(p)}>
                          <Icon name="trash" size={14} />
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
        <Modal
          title={editingPolicy ? `Edit ${editingPolicy.name}` : 'New retention policy'}
          onClose={() => setModalOpen(false)}
          onSubmit={handleSavePolicy}
        >
          <Field label="Name">
            <input
              type="text"
              required
              data-autofocus
              value={name}
              onChange={(e) => setName(e.target.value)}
              placeholder="e.g. CI builds cleanup"
            />
          </Field>

          <RepositoryPatternField
            value={repositoryPatterns}
            onChange={setRepositoryPatterns}
            repositories={availableRepos}
          />

          <div className="form-grid-2">
            <Field
              label="Keep the newest"
              optional
              help={
                <>
                  <p>How many images to keep in each repository, newest first.</p>
                  <p>An image counts once however many tags it has, and protected images do not take a place.</p>
                </>
              }
            >
              <input
                type="number"
                min={1}
                value={keepLastCount}
                onChange={(e) => setKeepLastCount(e.target.value)}
                placeholder="10"
              />
            </Field>

            <Field
              label="Delete after (days)"
              optional
              help={
                <>
                  <p>Images older than this are deleted, except the newest ones kept and protected ones.</p>
                  <p>
                    Ages come from the image's build date. Images without a real one (no date, or the 1970/1980
                    placeholder written by reproducible builds such as Jib, ko or Buildpacks) are never deleted
                    automatically.
                  </p>
                </>
              }
            >
              <input
                type="number"
                min={1}
                value={maxAgeDays}
                onChange={(e) => setMaxAgeDays(e.target.value)}
                placeholder="e.g. 30"
              />
            </Field>
          </div>

          <div className="form-grid-2">
            <Field
              label="Count only tags"
              optional
              describedBy={keepLastCount === '' ? countingHintId : undefined}
              help={
                <>
                  <p>
                    Only images with a tag matching one of these take a place among the newest kept, for example{' '}
                    <code>v*</code> for releases. Empty counts every image.
                  </p>
                  <p>Images that do not count are deleted, unless they are protected or, with Delete after, still recent.</p>
                </>
              }
            >
              <input
                type="text"
                spellCheck={false}
                disabled={keepLastCount === ''}
                value={countedTagPatterns}
                onChange={(e) => setCountedTagPatterns(e.target.value)}
                placeholder="e.g. v*"
              />
            </Field>

            <Field
              label="Don't count tags"
              optional
              describedBy={keepLastCount === '' ? countingHintId : undefined}
              help={
                <>
                  <p>
                    Tags matching these never take a place among the newest kept, for example <code>*.rc.*</code> for
                    release candidates. An image still counts if another of its tags does, so a release tagged on a
                    release candidate's image counts as a release.
                  </p>
                  <p>Images that do not count are deleted, unless they are protected or, with Delete after, still recent.</p>
                </>
              }
            >
              <input
                type="text"
                spellCheck={false}
                disabled={keepLastCount === ''}
                value={uncountedTagPatterns}
                onChange={(e) => setUncountedTagPatterns(e.target.value)}
                placeholder="e.g. *.rc.*"
              />
            </Field>
          </div>
          {keepLastCount === '' && (
            <span className="field-hint" id={countingHintId}>
              Set Keep the newest to choose which tags it counts.
            </span>
          )}

          <Field
            label="Protected tags"
            help={
              <>
                <p>Images with a tag matching any of these patterns are never deleted.</p>
                <p>
                  Separate patterns with commas or spaces. <code>*</code> matches any run of characters and{' '}
                  <code>?</code> exactly one, ignoring case. The same goes for the tag fields above.
                </p>
              </>
            }
          >
            <input
              type="text"
              spellCheck={false}
              value={protectedTagPatterns}
              onChange={(e) => setProtectedTagPatterns(e.target.value)}
              placeholder="e.g. latest, prod*, v*"
            />
          </Field>

          <div className="form-grid-2">
            <Field label="Runs">
              <select
                value={runIntervalHours}
                onChange={(e) => setRunIntervalHours(e.target.value)}
              >
                <option value="">By hand only</option>
                <option value="1">Every hour</option>
                <option value="24">Every day</option>
                <option value="168">Every week</option>
                <option value="720">Every 30 days</option>
              </select>
            </Field>

            <label className="row check-toggle align-end">
              <input
                type="checkbox"
                checked={isEnabled}
                onChange={(e) => setIsEnabled(e.target.checked)}
              />
              <span>Enabled: runs on its schedule</span>
            </label>
          </div>

          <div className="modal-foot">
            <button type="button" className="ghost" onClick={() => setModalOpen(false)}>
              Cancel
            </button>
            <button type="submit" className="primary" disabled={saving}>
              {saving && <span className="spin" aria-hidden="true" />}
              {editingPolicy ? 'Save changes' : 'Create policy'}
            </button>
          </div>
        </Modal>
      )}

      {executionReport && (
        <Modal
          title={`${executionReport.dryRun ? 'Preview' : 'Run report'}: ${executionReport.policyName}`}
          onClose={() => setExecutionReport(null)}
          size="xl"
        >
          <dl className="report-summary">
            <div>
              <dt>Repositories</dt>
              <dd>{executionReport.matchedRepositoriesCount}</dd>
            </div>
            <div>
              <dt>Tags checked</dt>
              <dd>{executionReport.evaluatedTagsCount}</dd>
            </div>
            <div>
              <dt>Protected tags</dt>
              <dd>{executionReport.protectedTagsCount}</dd>
            </div>
            <div className={executionReport.deletedDigestsCount > 0 ? 'err' : undefined}>
              <dt>{executionReport.dryRun ? 'Would delete' : 'Deleted'}</dt>
              <dd>
                {executionReport.deletedDigestsCount > 0 ? (
                  <>
                    {executionReport.deletedDigestsCount} {executionReport.deletedDigestsCount === 1 ? 'image' : 'images'}
                    <span className="muted small"> ({executionReport.deletedTagsCount} {executionReport.deletedTagsCount === 1 ? 'tag' : 'tags'})</span>
                  </>
                ) : (
                  'Nothing'
                )}
              </dd>
            </div>
            {executionReport.skippedSharedDigestTagsCount > 0 && (
              <div>
                <dt>Kept, shared with a kept tag</dt>
                <dd>{executionReport.skippedSharedDigestTagsCount}</dd>
              </div>
            )}
            {executionReport.skippedRepositoriesCount > 0 && (
              <div className="warn">
                <dt>Repositories skipped</dt>
                <dd>{executionReport.skippedRepositoriesCount}</dd>
              </div>
            )}
            {executionReport.failedDeletionsCount > 0 && (
              <div className="warn">
                <dt>Deletions failed</dt>
                <dd>{executionReport.failedDeletionsCount}</dd>
              </div>
            )}
          </dl>

          {executionReport.skippedRepositoriesCount > 0 && (
            <p className="muted note">
              Some tags could not be read from the registry. Those repositories were left untouched, because deleting
              without a complete picture could remove protected or recent tags that share an image. Run the policy
              again once the registry is healthy.
            </p>
          )}

          <div className="table-wrap bordered report-table">
            <table>
              <thead>
                <tr>
                  <th className="report-image">Image</th>
                  <th>Created</th>
                  <th>Outcome</th>
                  <th className="report-why">Why</th>
                </tr>
              </thead>
              <tbody>
                {executionReport.items?.length === 0 ? (
                  <tr>
                    <td colSpan={4} className="empty">No repository matched, so no tag was checked.</td>
                  </tr>
                ) : (
                  executionReport.items.map((item, idx) => {
                    const outcome = OUTCOMES[item.action] || { label: item.action, tone: '' }
                    return (
                      <tr key={idx}>
                        <td className="report-image">
                          <div className="mono">{item.tag ? `${item.repository}:${item.tag}` : item.repository}</div>
                          {item.digest && <div className="cell-sub"><Digest value={item.digest} short /></div>}
                        </td>
                        <td className="muted nowrap">{formatDate(item.createdAt)}</td>
                        <td><span className={`badge ${outcome.tone}`}>{outcome.label}</span></td>
                        <td className="muted small">{item.reason}</td>
                      </tr>
                    )
                  })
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
                Run now
              </button>
            )}
          </div>
        </Modal>
      )}
      {confirmDialog}
    </div>
  )
}
