import { useState } from 'react'
import { api, formatDate } from '../api'
import EmptyState from '../components/EmptyState'
import Field from '../components/Field'
import FilterBar from '../components/FilterBar'
import Access from '../components/Access'
import Icon from '../components/Icon'
import RepositoryPatternField, { PatternList } from '../components/RepositoryPatterns'
import { repositoryPatternsProblem } from '../repositoryPatterns'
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
    setFormPull(rule.canPull)
    setFormPush(rule.canPush)
    setFormDelete(rule.canDelete)
    setModalOpen(true)
  }

  async function handleSaveRule(e) {
    e.preventDefault()

    const problem = repositoryPatternsProblem(formPatterns)
    if (problem) {
      notify(problem, 'err')
      return
    }

    setSaving(true)
    try {
      if (editingRule) {
        await api.put(`/api/v1/RepositoryPermission/${editingRule.id}`, {
          repositoryPatterns: formPatterns,
          canPull: formPull,
          canPush: formPush,
          canDelete: formDelete
        })
        notify('Access policy saved', 'ok')
      } else {
        const payload = {
          repositoryPatterns: formPatterns,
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

      {isAdmin && (loading || permissions.length > 0 || filtered) && (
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
        <div className="table-wrap stackable">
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
                    {!isAdmin ? (
                      <EmptyState title="No access yet">Ask an admin for an access policy.</EmptyState>
                    ) : filtered ? (
                      <EmptyState
                        title="No policy matches this search"
                        action={
                          <button
                            type="button"
                            onClick={() => {
                              setFilterValue('')
                              setQuery({ ...NO_FILTER, searchBy })
                            }}
                          >
                            Clear search
                          </button>
                        }
                      />
                    ) : (
                      <EmptyState
                        title="No access policies yet"
                        action={
                          <button type="button" className="primary" onClick={openAddModal}>
                            <Icon name="plus" size={15} />
                            New policy
                          </button>
                        }
                      >
                        Without one, only admins can use the registry.
                      </EmptyState>
                    )}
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
                      <td data-label="Repositories">
                        <PatternList patterns={repoPatterns} />
                      </td>
                      <td data-label="Access">
                        <Access pull={rule.canPull} push={rule.canPush} delete={rule.canDelete} />
                      </td>
                      <td className="muted nowrap" data-label="Updated">{formatDate(rule.updatedAt)}</td>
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
            noun={['policy', 'policies']}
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
              <fieldset className="field">
                <legend>Applies to</legend>
                <div className="segmented">
                  <button
                    type="button"
                    className={targetMode === 'user' ? 'active' : ''}
                    aria-pressed={targetMode === 'user'}
                    onClick={() => setTargetMode('user')}
                  >
                    One account
                  </button>
                  <button
                    type="button"
                    className={targetMode === 'wildcard' ? 'active' : ''}
                    aria-pressed={targetMode === 'wildcard'}
                    onClick={() => setTargetMode('wildcard')}
                  >
                    Accounts matching a pattern
                  </button>
                </div>
              </fieldset>

              {targetMode === 'user' ? (
                <Field label="Account" hint="Admins are not listed: they can do everything without a policy.">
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
                </Field>
              ) : (
                <Field
                  label="Username pattern"
                  hint={
                    <>
                      A prefix ending in <code>*</code>. Covers every matching account that is not an admin, including
                      ones created later.
                    </>
                  }
                >
                  <input
                    type="text"
                    required
                    spellCheck={false}
                    value={formUsernamePattern}
                    onChange={(e) => setFormUsernamePattern(e.target.value)}
                    placeholder="e.g. rpi-*, lattepanda-* or site01_*"
                  />
                </Field>
              )}
            </>
          ) : (
            <Field label={editingRule.isWildcardUser ? 'Username pattern' : 'Account'}>
              <input type="text" value={editingRule.username} disabled />
            </Field>
          )}

          <RepositoryPatternField value={formPatterns} onChange={setFormPatterns} repositories={availableRepos} />

          <fieldset className="field">
            <legend>Allowed actions</legend>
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
          </fieldset>

          <div className="modal-foot">
            <button type="button" className="ghost" onClick={() => setModalOpen(false)}>
              Cancel
            </button>
            <button type="submit" className="primary" disabled={saving}>
              {saving && <span className="spin" aria-hidden="true" />}
              {editingRule ? 'Save changes' : 'Create policy'}
            </button>
          </div>
        </Modal>
      )}
      {confirmDialog}
    </div>
  )
}
