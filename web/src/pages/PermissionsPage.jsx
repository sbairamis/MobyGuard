import { useEffect, useState } from 'react'
import { api, formatDate } from '../api'
import Icon from '../components/Icon'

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

  const [permissions, setPermissions] = useState([])
  const [totalRecords, setTotalRecords] = useState(0)
  const [pageNumber, setPageNumber] = useState(1)
  const [pageSize] = useState(15)

  const [searchBy, setSearchBy] = useState('0')
  const [filterValue, setFilterValue] = useState('')
  const [loading, setLoading] = useState(true)

  const [usersList, setUsersList] = useState([])
  const [availableRepos, setAvailableRepos] = useState([])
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

  async function loadPermissions(page = pageNumber, overrideSearchBy = searchBy, overrideValue = filterValue) {
    setLoading(true)
    try {
      if (!isAdmin) {
        const myPerms = await api.get('/api/v1/RepositoryPermission/me')
        setPermissions(myPerms || [])
        setTotalRecords(myPerms?.length || 0)
      } else {
        const params = new URLSearchParams({
          PageNumber: String(page),
          PageSize: String(pageSize)
        })
        const trimmed = overrideValue.trim()
        if (overrideSearchBy === 'username' && trimmed) {
          params.set('Username', trimmed)
        } else if (overrideSearchBy === 'pattern' && trimmed) {
          params.set('RepositoryPattern', trimmed)
        }

        const res = await api.get(`/api/v1/RepositoryPermission?${params.toString()}`)
        setPermissions(res?.data || [])
        setTotalRecords(res?.totalRecords || 0)
      }
    } catch (err) {
      notify(err.message, 'err')
    } finally {
      setLoading(false)
    }
  }

  async function loadUsersForDropdown() {
    if (!isAdmin) return
    try {
      const res = await api.get('/api/v1/User?PageNumber=1&PageSize=100')
      const nonAdmins = (res?.data || []).filter((u) => u.userType !== 'Admin')
      setUsersList(nonAdmins)
    } catch {}
  }

  async function loadAvailableRepos() {
    if (!isAdmin) return
    try {
      const repos = await api.get('/api/v1/Registry/repositories')
      setAvailableRepos((repos || []).map((r) => r.name).filter(Boolean))
    } catch {}
  }

  useEffect(() => {
    loadPermissions(1)
    loadUsersForDropdown()
    loadAvailableRepos()
  }, [])

  useEffect(() => {
    if (!modalOpen) return
    function onKeyDown(e) {
      if (e.key === 'Escape') setModalOpen(false)
    }
    window.addEventListener('keydown', onKeyDown)
    return () => window.removeEventListener('keydown', onKeyDown)
  }, [modalOpen])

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
        notify('Permission policy updated.', 'ok')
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
        notify('Permission policy created.', 'ok')
      }
      setModalOpen(false)
      await loadPermissions(pageNumber)
    } catch (err) {
      notify(err.message, 'err')
    } finally {
      setSaving(false)
    }
  }

  async function handleDeleteRule(rule) {
    const targetLabel = rule.isWildcardUser ? `wildcard "${rule.usernamePattern}"` : `user "${rule.username}"`
    if (!window.confirm(`Delete permission policy "${rule.repositoryPattern}" for ${targetLabel}?`)) {
      return
    }
    try {
      await api.del(`/api/v1/RepositoryPermission/${rule.id}`)
      notify('Permission policy deleted.', 'ok')
      await loadPermissions(pageNumber)
    } catch (err) {
      notify(err.message, 'err')
    }
  }

  const totalPages = Math.max(1, Math.ceil(totalRecords / pageSize))

  return (
    <div className="page">
      <div className="page-head">
        <div>
          <h1>Repository Permissions (Policies)</h1>
        </div>
        {isAdmin && (
          <button className="primary" onClick={openAddModal}>
            <Icon name="plus" size={15} />
            New Permission Policy
          </button>
        )}
      </div>

      {isAdmin && (
        <div className="card filter-bar">
          <form
            className="row"
            onSubmit={(e) => {
              e.preventDefault()
              setPageNumber(1)
              loadPermissions(1)
            }}
          >
            <select
              value={searchBy}
              onChange={(e) => {
                setSearchBy(e.target.value)
                setFilterValue('')
              }}
              style={{ width: 215 }}
            >
              <option value="0">All Fields (No Filter)</option>
              <option value="username">By Username / Pattern</option>
              <option value="pattern">By Repository Pattern</option>
            </select>

            <input
              type="text"
              disabled={searchBy === '0'}
              placeholder={
                searchBy === '0'
                  ? 'Select a filter field first…'
                  : searchBy === 'username'
                    ? 'Enter username or pattern (e.g. rpi-*)…'
                    : 'Enter repository or pattern (e.g. namespace/*)…'
              }
              value={filterValue}
              onChange={(e) => setFilterValue(e.target.value)}
              style={{ width: 290 }}
            />

            <button type="submit">
              <Icon name="search" size={14} /> Search
            </button>

            {searchBy !== '0' && (
              <button
                type="button"
                className="ghost"
                onClick={() => {
                  setSearchBy('0')
                  setFilterValue('')
                  setPageNumber(1)
                  loadPermissions(1, '0', '')
                }}
              >
                Clear
              </button>
            )}
          </form>
        </div>
      )}

      <div className="card tight">
        <div className="table-wrap">
          <table>
            <thead>
              <tr>
                <th>ID</th>
                <th>User / Pattern</th>
                <th>Repositories</th>
                <th>Allowed Actions</th>
                <th>Updated</th>
                {isAdmin && <th className="num">Manage</th>}
              </tr>
            </thead>
            <tbody>
              {loading ? (
                <tr>
                  <td colSpan={isAdmin ? 6 : 5} className="empty">
                    <span className="spin" /> Loading policies…
                  </td>
                </tr>
              ) : permissions.length === 0 ? (
                <tr>
                  <td colSpan={isAdmin ? 6 : 5} className="empty">
                    No repository permission policies found.
                  </td>
                </tr>
              ) : (
                permissions.map((rule) => {
                  const repoPatterns = parsePatterns(rule)
                  return (
                    <tr key={rule.id}>
                      <td className="muted mono">#{rule.id}</td>
                      <td>
                        {rule.isWildcardUser ? (
                          <div className="row" style={{ gap: 6, flexWrap: 'wrap' }}>
                            <code style={{ fontSize: 13 }}>{rule.usernamePattern}</code>
                            <span className="badge warn">Wildcard User</span>
                          </div>
                        ) : (
                          <b>{rule.username}</b>
                        )}
                      </td>
                      <td>
                        <div className="row" style={{ gap: 6, flexWrap: 'wrap' }}>
                          {repoPatterns.map((pat) => (
                            <span key={pat} className="row" style={{ gap: 4 }}>
                              <code style={{ fontSize: 13 }}>{pat}</code>
                              {pat === '*' && (
                                <span className="badge purple">Global + Catalog</span>
                              )}
                              {pat.endsWith('/*') && (
                                <span className="badge accent">Namespace</span>
                              )}
                            </span>
                          ))}
                        </div>
                      </td>
                      <td>
                        <div className="row" style={{ gap: 5 }}>
                          {rule.canPull && <span className="badge info">pull</span>}
                          {rule.canPush && <span className="badge ok">push</span>}
                          {rule.canDelete && <span className="badge err">delete</span>}
                        </div>
                      </td>
                      <td className="muted">{formatDate(rule.updatedAt)}</td>
                      {isAdmin && (
                        <td className="num">
                          <div className="actions">
                            <button className="sm" onClick={() => openEditModal(rule)}>
                              <Icon name="edit" size={13} /> Edit
                            </button>
                            <button
                              className="danger sm"
                              aria-label={`Delete permission policy ${rule.repositoryPattern}`}
                              onClick={() => handleDeleteRule(rule)}
                            >
                              <Icon name="trash" size={13} />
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

        {isAdmin && totalPages > 1 && (
          <div className="pagination-bar">
            <span className="muted" style={{ fontSize: 12.5 }}>
              Page {pageNumber} of {totalPages} ({totalRecords} policies)
            </span>
            <div className="row" style={{ gap: 6 }}>
              <button
                className="sm"
                disabled={pageNumber <= 1}
                onClick={() => {
                  const next = pageNumber - 1
                  setPageNumber(next)
                  loadPermissions(next)
                }}
              >
                Previous
              </button>
              <button
                className="sm"
                disabled={pageNumber >= totalPages}
                onClick={() => {
                  const next = pageNumber + 1
                  setPageNumber(next)
                  loadPermissions(next)
                }}
              >
                Next
              </button>
            </div>
          </div>
        )}
      </div>

      {modalOpen && (
        <div className="modal-backdrop" onClick={() => setModalOpen(false)}>
          <form
            className="modal"
            style={{ maxWidth: 540 }}
            role="dialog"
            aria-modal="true"
            onClick={(e) => e.stopPropagation()}
            onSubmit={handleSaveRule}
          >
            <div className="modal-head">
              <h2>{editingRule ? `Edit Policy #${editingRule.id}` : 'Create Repository Permission Policy'}</h2>
              <button type="button" className="ghost icon-btn sm" aria-label="Close modal" onClick={() => setModalOpen(false)}>
                <Icon name="close" size={15} />
              </button>
            </div>

            {!editingRule ? (
              <>
                <div className="field">
                  Policy Target
                  <div className="segmented">
                    <button
                      type="button"
                      className={targetMode === 'user' ? 'active' : ''}
                      onClick={() => setTargetMode('user')}
                    >
                      Specific User
                    </button>
                    <button
                      type="button"
                      className={targetMode === 'wildcard' ? 'active' : ''}
                      onClick={() => setTargetMode('wildcard')}
                    >
                      Wildcard Pattern (e.g. rpi-*)
                    </button>
                  </div>
                </div>

                {targetMode === 'user' ? (
                  <label className="field">
                    User / Service Account
                    <select
                      required
                      value={formUserId}
                      onChange={(e) => setFormUserId(e.target.value)}
                    >
                      <option value="" disabled>Select user…</option>
                      {usersList.map((u) => (
                        <option key={u.id} value={u.id}>
                          {u.username} ({u.userType})
                        </option>
                      ))}
                    </select>
                    <span className="field-hint">Note: Admin accounts automatically have full access to all repositories.</span>
                  </label>
                ) : (
                  <label className="field">
                    Username Pattern
                    <input
                      type="text"
                      required
                      value={formUsernamePattern}
                      onChange={(e) => setFormUsernamePattern(e.target.value)}
                      placeholder="rpi-*, lattepanda-*, or site01_*"
                    />
                    <span className="field-hint">
                      Prefix wildcard ending in <code>*</code>. Applies automatically to every matching non-admin user or service account.
                    </span>
                  </label>
                )}
              </>
            ) : (
              <div className="field">
                {editingRule.isWildcardUser ? 'Wildcard Username Pattern' : 'User'}
                <input type="text" value={editingRule.username} disabled />
              </div>
            )}

            <div className="field">
              Repositories / Patterns
              <div className="row" style={{ gap: 6 }}>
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
                  placeholder="Add repo or pattern (e.g. team-a/api, namespace/*, or *)"
                />
                <button type="button" onClick={handleCommitInput}>
                  <Icon name="plus" size={14} /> Add
                </button>
              </div>
              <span className="field-hint">
                Press <b>Enter</b> or comma to add multiple repositories to this single policy. Supports exact repos, <code>namespace/*</code>, or <code>*</code>.
              </span>

              {formPatterns.length > 0 && (
                <div className="chip-list" style={{ marginTop: 4 }}>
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
                <div style={{ marginTop: 4 }}>
                  <div className="field-hint" style={{ marginBottom: 4 }}>
                    Existing registry repositories (click to toggle):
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
                        >
                          {selected ? '✓ ' : '+ '}
                          {repo}
                        </button>
                      )
                    })}
                  </div>
                </div>
              )}
            </div>

            <div className="field">
              Allowed Registry Actions
              <div className="row" style={{ gap: 16, marginTop: 4 }}>
                <label className="row" style={{ gap: 6, cursor: 'pointer', color: 'var(--text)' }}>
                  <input
                    type="checkbox"
                    checked={formPull}
                    onChange={(e) => setFormPull(e.target.checked)}
                    style={{ width: 16, height: 16 }}
                  />
                  <b>Pull</b> <span className="muted">(read/download)</span>
                </label>

                <label className="row" style={{ gap: 6, cursor: 'pointer', color: 'var(--text)' }}>
                  <input
                    type="checkbox"
                    checked={formPush}
                    onChange={(e) => setFormPush(e.target.checked)}
                    style={{ width: 16, height: 16 }}
                  />
                  <b>Push</b> <span className="muted">(upload tags/blobs)</span>
                </label>

                <label className="row" style={{ gap: 6, cursor: 'pointer', color: 'var(--text)' }}>
                  <input
                    type="checkbox"
                    checked={formDelete}
                    onChange={(e) => setFormDelete(e.target.checked)}
                    style={{ width: 16, height: 16 }}
                  />
                  <b>Delete</b> <span className="muted">(remove manifests)</span>
                </label>
              </div>
            </div>

            <div className="modal-foot">
              <button type="button" className="ghost" onClick={() => setModalOpen(false)}>
                Cancel
              </button>
              <button type="submit" className="primary" disabled={saving}>
                {saving ? <span className="spin" /> : (editingRule ? 'Save Changes' : 'Create Policy')}
              </button>
            </div>
          </form>
        </div>
      )}
    </div>
  )
}
