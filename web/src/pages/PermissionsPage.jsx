import { useState } from 'react'
import { api, formatDate } from '../api'
import FilterBar from '../components/FilterBar'
import Access from '../components/Access'
import Icon from '../components/Icon'
import Modal from '../components/Modal'
import Pagination from '../components/Pagination'
import { useApiQuery } from '../hooks/useApiQuery'
import { useConfirm } from '../hooks/useConfirm'

const PAGE_SIZE = 15
const NO_FILTER = { page: 1, searchBy: 'username', value: '' }

const FILTER_FIELDS = [
  { value: 'username', label: 'Username', placeholder: 'Username or pattern, like rpi-*' },
  { value: 'pattern', label: 'Repository', placeholder: 'Repository or pattern, like team-a/*' }
]

function parsePatterns(rule) {
  if (Array.isArray(rule?.repositoryPatterns) && rule.repositoryPatterns.length > 0) {
    return rule.repositoryPatterns
  }
  return String(rule?.repositoryPattern || '')
    .split(',')
    .map((s) => s.trim())
    .filter(Boolean)
}

export default function PermissionsPage({ user, notify }) {
  const isAdmin = user?.userType === 'Admin'

  // The filter as edited in the bar, and the one the table shows (applied on Search).
  const [searchBy, setSearchBy] = useState('username')
  const [filterValue, setFilterValue] = useState('')
  const [query, setQuery] = useState(NO_FILTER)

  const [modalOpen, setModalOpen] = useState(false)
  const [editingRule, setEditingRule] = useState(null)

  const [targetMode, setTargetMode] = useState('user') // 'user' | 'wildcard'
  const [formUserId, setFormUserId] = useState('')
  const [formUsernamePattern, setFormUsernamePattern] = useState('')
  const [formPatterns, setFormPatterns] = useState([])
  const [patternInput, setPatternInput] = useState('')
  const [formPull, setFormPull] = useState(true)
  const [formPush, setFormPush] = useState(false)
  const [formDelete, setFormDelete] = useState(false)
  const [saving, setSaving] = useState(false)
  const [confirm, confirmDialog] = useConfirm()

  // Admins see every policy, paged and filterable; other users see the policies that apply to them.
  const params = new URLSearchParams({
    PageNumber: String(query.page),
    PageSize: String(PAGE_SIZE)
  })
  const trimmed = query.value.trim()
  if (query.searchBy === 'username' && trimmed) {
    params.set('Username', trimmed)
  } else if (query.searchBy === 'pattern' && trimmed) {
    params.set('RepositoryPattern', trimmed)
  }

  const permissionsQuery = useApiQuery(
    isAdmin ? `/api/v1/RepositoryPermission?${params}` : '/api/v1/RepositoryPermission/me',
    { onError: (err) => notify(err.message, 'err') }
  )
  const result = permissionsQuery.data ?? permissionsQuery.previousData
  const permissions = (isAdmin ? result?.data : result) || []
  const totalRecords = (isAdmin ? result?.totalRecords : result?.length) || 0
  const loading = permissionsQuery.loading

  const usersList = (useApiQuery(isAdmin ? '/api/v1/User?PageNumber=1&PageSize=100' : null).data?.data || [])
    .filter((u) => u.userType !== 'Admin')
  const availableRepos = (useApiQuery(isAdmin ? '/api/v1/Registry/repositories' : null).data || [])
    .map((r) => r.name)
    .filter(Boolean)

  function openAddModal() {
    setEditingRule(null)
    setTargetMode(usersList.length > 0 ? 'user' : 'wildcard')
    setFormUserId(usersList[0]?.id ? String(usersList[0].id) : '')
    setFormUsernamePattern('')
    setFormPatterns([])
    setPatternInput('')
    setFormPull(true)
    setFormPush(false)
    setFormDelete(false)
    setModalOpen(true)
  }

  function openEditModal(rule) {
    setEditingRule(rule)
    setTargetMode(rule.isWildcardUser ? 'wildcard' : 'user')
    setFormUserId(rule.userId ? String(rule.userId) : '')
    setFormUsernamePattern(rule.usernamePattern || '')
    setFormPatterns(parsePatterns(rule))
    setPatternInput('')
    setFormPull(rule.canPull)
    setFormPush(rule.canPush)
    setFormDelete(rule.canDelete)
    setModalOpen(true)
  }

  function addPatternsFromText(rawText) {
    const items = String(rawText || '')
      .split(/[,;\n\r]+/)
      .map((s) => s.trim().toLowerCase())
      .filter(Boolean)

    if (items.length === 0) return

    setFormPatterns((prev) => {
      const next = [...prev]
      for (const item of items) {
        if (!next.includes(item)) {
          next.push(item)
        }
      }
      return next
    })
  }

  function handleCommitInput() {
    if (!patternInput.trim()) return
    addPatternsFromText(patternInput)
    setPatternInput('')
  }

  function toggleCatalogRepo(repoName) {
    const normalized = repoName.trim().toLowerCase()
    setFormPatterns((prev) =>
      prev.includes(normalized)
        ? prev.filter((p) => p !== normalized)
        : [...prev, normalized]
    )
  }

  function removePattern(target) {
    setFormPatterns((prev) => prev.filter((p) => p !== target))
  }

  async function handleSaveRule(e) {
    e.preventDefault()

    // Merge any un-committed text currently typed in the repository input box
    const pendingItems = patternInput
      .split(/[,;\n\r]+/)
      .map((s) => s.trim().toLowerCase())
      .filter(Boolean)

    const mergedPatterns = Array.from(new Set([...formPatterns, ...pendingItems]))

    if (mergedPatterns.length === 0) {
      notify('Add at least one repository or pattern.', 'err')
      return
    }

    setSaving(true)
    try {
      if (editingRule) {
        await api.put(`/api/v1/RepositoryPermission/${editingRule.id}`, {
          repositoryPatterns: mergedPatterns,
          canPull: formPull,
          canPush: formPush,
          canDelete: formDelete
        })
        notify('Access policy saved', 'ok')
      } else {
        const payload = {
          repositoryPatterns: mergedPatterns,
          canPull: formPull,
          canPush: formPush,
          canDelete: formDelete
        }

        if (targetMode === 'wildcard') {
          payload.usernamePattern = formUsernamePattern.trim().toLowerCase()
        } else {
          payload.userId = Number(formUserId)
        }

        await api.post('/api/v1/RepositoryPermission', payload)
        notify('Access policy created', 'ok')
      }
      setModalOpen(false)
      permissionsQuery.reload()
    } catch (err) {
      notify(err.message, 'err')
    } finally {
      setSaving(false)
    }
  }

  async function handleDeleteRule(rule) {
    const target = rule.isWildcardUser ? `Accounts matching ${rule.usernamePattern}` : rule.username
    const confirmed = await confirm({
      title: 'Delete this access policy?',
      message: `${target} lose the access it gives to ${parsePatterns(rule).join(', ')}, unless another policy gives it too.`,
      confirmLabel: 'Delete policy'
    })
    if (!confirmed) return
    try {
      await api.del(`/api/v1/RepositoryPermission/${rule.id}`)
      notify('Access policy deleted', 'ok')
      permissionsQuery.reload()
    } catch (err) {
      notify(err.message, 'err')
    }
  }

  const filtered = Boolean(query.value.trim())
  const who = (rule) => (rule.isWildcardUser ? rule.usernamePattern : rule.username)

  return (
    <div className="page">
      <div className="page-head">
        <div>
          <h1>{isAdmin ? 'Access policies' : 'My access'}</h1>
          <p className="sub">
            {isAdmin
              ? 'Who can pull, push or delete which repositories. Admins can do everything without a policy.'
              : 'The repositories you can pull, push or delete. Ask an admin if you need more.'}
          </p>
        </div>
        {isAdmin && (
          <button className="primary" onClick={openAddModal}>
            <Icon name="plus" size={15} />
            New policy
          </button>
        )}
      </div>

      {isAdmin && (
        <FilterBar
          fields={FILTER_FIELDS}
          field={searchBy}
          value={filterValue}
          onChange={(field, value) => {
            setSearchBy(field)
            setFilterValue(value)
          }}
          onSearch={() => {
            setQuery({ page: 1, searchBy, value: filterValue })
            permissionsQuery.reload()
          }}
          onClear={() => {
            setFilterValue('')
            setQuery({ ...NO_FILTER, searchBy })
          }}
        />
      )}

      <div className="card tight">
        <div className="table-wrap">
          <table>
            <thead>
              <tr>
                {isAdmin && <th>Who</th>}
                <th>Repositories</th>
                <th>Access</th>
                <th>Updated</th>
                {isAdmin && <th className="num"><span className="visually-hidden">Actions</span></th>}
              </tr>
            </thead>
            <tbody>
              {loading && !permissions.length ? (
                <tr>
                  <td colSpan={isAdmin ? 5 : 3} className="empty">
                    <span className="spin" /> Loading policies…
                  </td>
                </tr>
              ) : permissions.length === 0 ? (
                <tr>
                  <td colSpan={isAdmin ? 5 : 3} className="empty">
                    {!isAdmin
                      ? 'You have no access to any repository yet. Ask an admin for a policy.'
                      : filtered
                        ? 'No policy matches this search.'
                        : 'No policies yet. Without one, only admins can use the registry.'}
                  </td>
                </tr>
              ) : (
                permissions.map((rule) => {
                  const repoPatterns = parsePatterns(rule)
                  return (
                    <tr key={rule.id}>
                      {isAdmin && (
                        <td>
                          {rule.isWildcardUser ? (
                            <>
                              <code className="pattern-code">{rule.usernamePattern}</code>
                              <div className="cell-sub">Every matching account</div>
                            </>
                          ) : (
                            <span className="cell-title">{rule.username}</span>
                          )}
                        </td>
                      )}
                      <td>
                        <div className="row gap-6">
                          {repoPatterns.map((pat) => (
                            <code key={pat} className="pattern-code" title={pat === '*' ? 'Every repository' : pat.endsWith('/*') ? `Every repository in ${pat.slice(0, -2)}` : undefined}>
                              {pat}
                            </code>
                          ))}
                          {repoPatterns.includes('*') && <span className="muted small">every repository</span>}
                        </div>
                      </td>
                      <td>
                        <Access pull={rule.canPull} push={rule.canPush} delete={rule.canDelete} />
                      </td>
                      <td className="muted nowrap">{formatDate(rule.updatedAt)}</td>
                      {isAdmin && (
                        <td className="num">
                          <div className="actions">
                            <button className="ghost icon-btn sm" aria-label={`Edit the policy for ${who(rule)}`} title="Edit" onClick={() => openEditModal(rule)}>
                              <Icon name="edit" size={14} />
                            </button>
                            <button
                              className="ghost danger icon-btn sm"
                              aria-label={`Delete the policy for ${who(rule)}`}
                              title="Delete"
                              onClick={() => handleDeleteRule(rule)}
                            >
                              <Icon name="trash" size={14} />
                            </button>
                          </div>
                        </td>
                      )}
                    </tr>
                  )
                })
              )}
            </tbody>
          </table>
        </div>

        {isAdmin && (
          <Pagination
            page={query.page}
            pageSize={PAGE_SIZE}
            total={totalRecords}
            noun="policies"
            onPageChange={(next) => setQuery((q) => ({ ...q, page: next }))}
          />
        )}
      </div>

      {modalOpen && (
        <Modal
          title={editingRule ? `Edit the policy for ${editingRule.isWildcardUser ? editingRule.usernamePattern : editingRule.username}` : 'New access policy'}
          onClose={() => setModalOpen(false)}
          onSubmit={handleSaveRule}
          size="lg"
        >
          {!editingRule ? (
            <>
              <div className="field">
                Applies to
                <div className="segmented">
                  <button
                    type="button"
                    className={targetMode === 'user' ? 'active' : ''}
                    onClick={() => setTargetMode('user')}
                  >
                    One account
                  </button>
                  <button
                    type="button"
                    className={targetMode === 'wildcard' ? 'active' : ''}
                    onClick={() => setTargetMode('wildcard')}
                  >
                    Accounts matching a pattern
                  </button>
                </div>
              </div>

              {targetMode === 'user' ? (
                <label className="field">
                  Account
                  <select
                    required
                    value={formUserId}
                    onChange={(e) => setFormUserId(e.target.value)}
                  >
                    <option value="" disabled>Choose an account</option>
                    {usersList.map((u) => (
                      <option key={u.id} value={u.id}>
                        {u.username} ({u.userType})
                      </option>
                    ))}
                  </select>
                  <span className="field-hint">Admins are not listed: they can do everything without a policy.</span>
                </label>
              ) : (
                <label className="field">
                  Username pattern
                  <input
                    type="text"
                    required
                    spellCheck={false}
                    value={formUsernamePattern}
                    onChange={(e) => setFormUsernamePattern(e.target.value)}
                    placeholder="rpi-*, lattepanda-*, or site01_*"
                  />
                  <span className="field-hint">
                    A prefix ending in <code>*</code>. Covers every matching account that is not an admin, including ones created later.
                  </span>
                </label>
              )}
            </>
          ) : (
            <div className="field">
              {editingRule.isWildcardUser ? 'Username pattern' : 'Account'}
              <input type="text" value={editingRule.username} disabled />
            </div>
          )}

          <div className="field">
            Repositories
            <div className="input-with-button">
              <input
                type="text"
                value={patternInput}
                onChange={(e) => setPatternInput(e.target.value)}
                onKeyDown={(e) => {
                  if (e.key === 'Enter' || e.key === ',') {
                    e.preventDefault()
                    handleCommitInput()
                  }
                }}
                spellCheck={false}
                aria-label="Repository or pattern to add"
                placeholder="team-a/api, team-a/*, or *"
              />
              <button type="button" onClick={handleCommitInput}>
                <Icon name="plus" size={14} /> Add
              </button>
            </div>
            <span className="field-hint">
              Press Enter or type a comma to add each one. Use <code>namespace/*</code> for a whole namespace, or <code>*</code> for every repository.
            </span>

            {formPatterns.length > 0 && (
              <div className="chip-list mt-4">
                {formPatterns.map((pat) => (
                  <span key={pat} className="chip mono">
                    {pat}
                    <button
                      type="button"
                      aria-label={`Remove ${pat}`}
                      onClick={() => removePattern(pat)}
                    >
                      ×
                    </button>
                  </span>
                ))}
              </div>
            )}

            {availableRepos.length > 0 && (
              <div className="mt-4">
                <div className="field-hint mb-4">
                  Repositories in the registry: select to add or remove
                </div>
                <div className="repo-picker">
                  {availableRepos.map((repo) => {
                    const selected = formPatterns.includes(repo.toLowerCase())
                    return (
                      <button
                        key={repo}
                        type="button"
                        className={`repo-option${selected ? ' selected' : ''}`}
                        onClick={() => toggleCatalogRepo(repo)}
                        aria-pressed={selected}
                      >
                        {repo}
                      </button>
                    )
                  })}
                </div>
              </div>
            )}
          </div>

          <div className="field">
            Allowed actions
            <div className="row check-group">
              <label className="row check-option">
                <input
                  type="checkbox"
                  checked={formPull}
                  onChange={(e) => setFormPull(e.target.checked)}
                />
                Pull <span className="muted">download images</span>
              </label>

              <label className="row check-option">
                <input
                  type="checkbox"
                  checked={formPush}
                  onChange={(e) => setFormPush(e.target.checked)}
                />
                Push <span className="muted">upload images and tags</span>
              </label>

              <label className="row check-option">
                <input
                  type="checkbox"
                  checked={formDelete}
                  onChange={(e) => setFormDelete(e.target.checked)}
                />
                Delete <span className="muted">remove images and tags</span>
              </label>
            </div>
          </div>

          <div className="modal-foot">
            <button type="button" className="ghost" onClick={() => setModalOpen(false)}>
              Cancel
            </button>
            <button type="submit" className="primary" disabled={saving}>
              {saving ? <span className="spin" /> : (editingRule ? 'Save changes' : 'Create policy')}
            </button>
          </div>
        </Modal>
      )}
      {confirmDialog}
    </div>
  )
}
