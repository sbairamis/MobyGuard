import { useState } from 'react'
import { api, formatDate } from '../api'
import EmptyState from '../components/EmptyState'
import Field from '../components/Field'
import FilterBar from '../components/FilterBar'
import Icon from '../components/Icon'
import Modal from '../components/Modal'
import RepositoryPatternField, { PatternList } from '../components/RepositoryPatterns'
import { parseRepositoryPatterns, repositoryPatternsProblem } from '../repositoryPatterns'
import { useApiQuery } from '../hooks/useApiQuery'
import { useConfirm } from '../hooks/useConfirm'

const FILTER_FIELDS = [
  { value: 'name', label: 'Name', placeholder: 'Name contains…' },
  {
    value: 'provider',
    label: 'App',
    optionsPlaceholder: 'Any app',
    options: [
      { value: 'slack', label: 'Slack' },
      { value: 'discord', label: 'Discord' },
      { value: 'teams', label: 'Microsoft Teams' }
    ]
  },
  { value: 'pattern', label: 'Repository', placeholder: 'Repository pattern contains…' }
]

export default function WebhooksPage({ notify }) {
  const subscriptionsQuery = useApiQuery('/api/v1/WebhookSubscription', { onError: (err) => notify(err.message, 'err') })
  const subscriptions = (subscriptionsQuery.data ?? subscriptionsQuery.previousData) || []
  const loading = subscriptionsQuery.loading

  const [searchBy, setSearchBy] = useState('name')
  const [filterValue, setFilterValue] = useState('')

  const [modalOpen, setModalOpen] = useState(false)
  const [editingSub, setEditingSub] = useState(null)

  const [name, setName] = useState('')
  const [provider, setProvider] = useState('Slack')
  const [targetUrl, setTargetUrl] = useState('')
  const [repositoryPatterns, setRepositoryPatterns] = useState(['*'])
  const [notifyOnPush, setNotifyOnPush] = useState(true)
  const [notifyOnDelete, setNotifyOnDelete] = useState(true)
  const [notifyOnRetention, setNotifyOnRetention] = useState(true)
  const [isEnabled, setIsEnabled] = useState(true)
  const [saving, setSaving] = useState(false)
  const [confirm, confirmDialog] = useConfirm()

  const [testingId, setTestingId] = useState(null)
  const availableRepos = (useApiQuery(modalOpen ? '/api/v1/Registry/repositories' : null).data || [])
    .map((r) => r.name)
    .filter(Boolean)

  function openCreateModal() {
    setEditingSub(null)
    setName('')
    setProvider('Slack')
    setTargetUrl('')
    setRepositoryPatterns(['*'])
    setNotifyOnPush(true)
    setNotifyOnDelete(true)
    setNotifyOnRetention(true)
    setIsEnabled(true)
    setModalOpen(true)
  }

  function openEditModal(sub) {
    setEditingSub(sub)
    setName(sub.name)
    setProvider(sub.provider)
    setTargetUrl('')
    setRepositoryPatterns(parseRepositoryPatterns(sub.repositoryPattern))
    setNotifyOnPush(sub.notifyOnPush)
    setNotifyOnDelete(sub.notifyOnDelete)
    setNotifyOnRetention(sub.notifyOnRetention)
    setIsEnabled(sub.isEnabled)
    setModalOpen(true)
  }

  async function handleSave(e) {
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
        provider,
        targetUrl: targetUrl.trim(),
        repositoryPattern: repositoryPatterns.join(','),
        notifyOnPush,
        notifyOnDelete,
        notifyOnRetention,
        isEnabled
      }

      if (editingSub) {
        await api.put(`/api/v1/WebhookSubscription/${editingSub.id}`, payload)
        notify(`Changes to “${payload.name}” saved`, 'ok')
      } else {
        await api.post('/api/v1/WebhookSubscription', payload)
        notify(`“${payload.name}” added`, 'ok')
      }

      setModalOpen(false)
      subscriptionsQuery.reload()
    } catch (err) {
      notify(err.message, 'err')
    } finally {
      setSaving(false)
    }
  }

  async function handleDelete(sub) {
    const confirmed = await confirm({
      title: `Remove “${sub.name}”?`,
      message: 'MobyGuard stops posting to this channel. The channel itself is not changed.',
      confirmLabel: 'Remove channel'
    })
    if (!confirmed) return
    try {
      await api.del(`/api/v1/WebhookSubscription/${sub.id}`)
      notify(`“${sub.name}” removed`, 'ok')
      subscriptionsQuery.reload()
    } catch (err) {
      notify(err.message, 'err')
    }
  }

  async function handleTest(sub) {
    setTestingId(sub.id)
    try {
      const res = await api.post(`/api/v1/WebhookSubscription/${sub.id}/test`)
      if (res?.success) {
        notify(`Test message delivered to “${sub.name}”`, 'ok')
      } else {
        notify(`“${sub.name}” did not accept the test message (HTTP ${res?.statusCode || 0}): ${res?.responseBody || 'no answer'}`, 'err')
      }
      subscriptionsQuery.reload()
    } catch (err) {
      notify(err.message, 'err')
    } finally {
      setTestingId(null)
    }
  }

  const filtered = subscriptions.filter((sub) => {
    if (!filterValue.trim()) return true
    const val = filterValue.trim().toLowerCase()
    if (searchBy === 'name') return sub.name.toLowerCase().includes(val)
    if (searchBy === 'provider') return sub.provider.toLowerCase() === val
    if (searchBy === 'pattern') return sub.repositoryPattern.toLowerCase().includes(val)
    return true
  })

  const providerName = (p) => (p === 'Teams' ? 'Microsoft Teams' : p)
  const topics = (sub) =>
    [sub.notifyOnPush && 'pushes', sub.notifyOnDelete && 'deletes', sub.notifyOnRetention && 'retention runs'].filter(Boolean)

  return (
    <div className="page">
      <div className="page-head">
        <div>
          <h1>Notifications</h1>
          <p className="sub">Post pushes, deletes and retention runs to a Slack, Teams or Discord channel.</p>
        </div>
        <button className="primary" onClick={openCreateModal}>
          <Icon name="plus" size={15} />
          Add channel
        </button>
      </div>

      {(loading || subscriptions.length > 0) && (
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
        <div className="table-wrap stackable">
          <table>
            <thead>
              <tr>
                <th>Channel</th>
                <th>Repositories</th>
                <th>Posts about</th>
                <th>Status</th>
                <th>Last post</th>
                <th className="num"><span className="visually-hidden">Actions</span></th>
              </tr>
            </thead>
            <tbody>
              {loading && !subscriptions.length ? (
                <tr>
                  <td colSpan={6} className="empty">
                    <span className="spin" /> Loading channels…
                  </td>
                </tr>
              ) : filtered.length === 0 ? (
                <tr>
                  <td colSpan={6} className="empty">
                    {subscriptions.length ? (
                      <EmptyState
                        title="No channel matches this search"
                        action={<button type="button" onClick={() => setFilterValue('')}>Clear search</button>}
                      />
                    ) : (
                      <EmptyState
                        title="No channels yet"
                        action={
                          <button type="button" className="primary" onClick={openCreateModal}>
                            <Icon name="plus" size={15} />
                            Add channel
                          </button>
                        }
                      >
                        Add one to hear about pushes and deletes where your team already talks.
                      </EmptyState>
                    )}
                  </td>
                </tr>
              ) : (
                filtered.map((sub) => {
                  const delivered = sub.lastStatusCode >= 200 && sub.lastStatusCode < 300
                  const about = topics(sub)
                  return (
                    <tr key={sub.id}>
                      <td>
                        <div className="cell-title">{sub.name}</div>
                        <div className="cell-sub">{providerName(sub.provider)}</div>
                      </td>
                      <td data-label="Repositories"><PatternList patterns={parseRepositoryPatterns(sub.repositoryPattern)} /></td>
                      <td data-label="Posts about">{about.length ? about.join(', ').replace(/^./, (c) => c.toUpperCase()) : <span className="muted">Nothing</span>}</td>
                      <td data-label="Status">
                        <span className={`status ${sub.isEnabled ? 'ok' : 'off'}`}>
                          {sub.isEnabled ? 'Enabled' : 'Disabled'}
                        </span>
                      </td>
                      <td className="nowrap" data-label="Last post">
                        {sub.lastTriggeredAt ? (
                          <>
                            <div>{formatDate(sub.lastTriggeredAt)}</div>
                            <div className={`cell-sub ${delivered ? '' : 'warn-text'}`}>
                              {delivered ? 'Delivered' : 'Failed'}
                              {sub.lastStatusCode ? ` (HTTP ${sub.lastStatusCode})` : ''}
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
                            disabled={testingId === sub.id}
                            title="Post a test message to this channel"
                            onClick={() => handleTest(sub)}
                          >
                            {testingId === sub.id && <span className="spin" aria-hidden="true" />}
                            Send test
                          </button>
                          <button className="ghost icon-btn sm" aria-label={`Edit ${sub.name}`} title="Edit" onClick={() => openEditModal(sub)}>
                            <Icon name="edit" size={14} />
                          </button>
                          <button className="ghost danger icon-btn sm" aria-label={`Delete webhook ${sub.name}`} title="Remove" onClick={() => handleDelete(sub)}>
                            <Icon name="trash" size={14} />
                          </button>
                        </div>
                      </td>
                    </tr>
                  )
                })
              )}
            </tbody>
          </table>
        </div>
      </div>

      {modalOpen && (
        <Modal
          title={editingSub ? `Edit ${editingSub.name}` : 'Add a channel'}
          onClose={() => setModalOpen(false)}
          onSubmit={handleSave}
        >
          <div className="form-grid-2">
            <Field label="Name">
              <input
                type="text"
                required
                data-autofocus
                value={name}
                onChange={(e) => setName(e.target.value)}
                placeholder="e.g. Team A deploys"
              />
            </Field>

            <Field label="App">
              <select value={provider} onChange={(e) => setProvider(e.target.value)}>
                <option value="Slack">Slack</option>
                <option value="Discord">Discord</option>
                <option value="Teams">Microsoft Teams</option>
              </select>
            </Field>
          </div>

          <Field
            label="Incoming webhook URL"
            hint={
              editingSub
                ? 'Leave it empty to keep the current URL.'
                : `Create it in ${provider === 'Teams' ? 'Microsoft Teams' : provider} for the channel to post to. Only public HTTPS addresses are accepted.`
            }
          >
            <input
              type="url"
              spellCheck={false}
              required={!editingSub}
              value={targetUrl}
              onChange={(e) => setTargetUrl(e.target.value)}
              placeholder={
                editingSub
                  ? editingSub.targetUrl
                  : provider === 'Slack'
                    ? 'https://hooks.slack.com/services/T000.../B000.../XXXX...'
                    : provider === 'Discord'
                      ? 'https://discord.com/api/webhooks/123456789/abcdef...'
                      : 'https://prod-00.westus.logic.azure.com:443/workflows/...'
              }
            />
          </Field>

          <RepositoryPatternField
            value={repositoryPatterns}
            onChange={setRepositoryPatterns}
            repositories={availableRepos}
          />

          <fieldset className="field">
            <legend>Post about</legend>
            <div className="row check-group">
              <label className="row check-option">
                <input
                  type="checkbox"
                  checked={notifyOnPush}
                  onChange={(e) => setNotifyOnPush(e.target.checked)}
                />
                Pushes
              </label>

              <label className="row check-option">
                <input
                  type="checkbox"
                  checked={notifyOnDelete}
                  onChange={(e) => setNotifyOnDelete(e.target.checked)}
                />
                Deletes
              </label>

              <label className="row check-option">
                <input
                  type="checkbox"
                  checked={notifyOnRetention}
                  onChange={(e) => setNotifyOnRetention(e.target.checked)}
                />
                Retention runs
              </label>
            </div>
          </fieldset>

          <label className="row check-toggle">
            <input
              type="checkbox"
              checked={isEnabled}
              onChange={(e) => setIsEnabled(e.target.checked)}
            />
            <span>Enabled</span>
          </label>

          <div className="modal-foot">
            <button type="button" className="ghost" onClick={() => setModalOpen(false)}>
              Cancel
            </button>
            <button type="submit" className="primary" disabled={saving}>
              {saving && <span className="spin" aria-hidden="true" />}
              {editingSub ? 'Save changes' : 'Add channel'}
            </button>
          </div>
        </Modal>
      )}
      {confirmDialog}
    </div>
  )
}
