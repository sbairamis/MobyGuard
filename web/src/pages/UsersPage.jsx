import { useState } from 'react'
import { api, formatDate } from '../api'
import FilterBar from '../components/FilterBar'
import Icon from '../components/Icon'
import Modal from '../components/Modal'
import Pagination from '../components/Pagination'
import { useApiQuery } from '../hooks/useApiQuery'
import { useConfirm } from '../hooks/useConfirm'

const PAGE_SIZE = 15
const PASSWORD_HINT = '8–64 characters with upper- and lowercase letters, a number and a symbol. No spaces.'
const NO_FILTER = { page: 1, searchBy: 'username', value: '' }

export default function UsersPage({ user: currentUser, notify }) {
  const isAdmin = currentUser?.userType === 'Admin'

  // The filter as edited in the bar, and the one the table shows (applied on Search).
  const [searchBy, setSearchBy] = useState('username')
  const [filterValue, setFilterValue] = useState('')
  const [query, setQuery] = useState(NO_FILTER)

  const [modalMode, setModalMode] = useState(null) // 'add' | 'edit' | 'password'
  const [selectedUser, setSelectedUser] = useState(null)

  const [username, setUsername] = useState('')
  const [password, setPassword] = useState('')
  const [userTypeId, setUserTypeId] = useState('')
  const [isActive, setIsActive] = useState(true)
  const [description, setDescription] = useState('')
  const [saving, setSaving] = useState(false)
  const [confirm, confirmDialog] = useConfirm()

  const userTypes = useApiQuery('/api/v1/UserType').data || []

  const params = new URLSearchParams({
    PageNumber: String(query.page),
    PageSize: String(PAGE_SIZE)
  })
  const trimmed = query.value.trim()
  if (query.searchBy === 'username' && trimmed) {
    params.set('Username', trimmed)
  } else if (query.searchBy === 'role' && trimmed) {
    params.set('UserTypeId', trimmed)
  } else if (query.searchBy === 'status' && trimmed) {
    params.set('IsActive', trimmed)
  }

  const usersQuery = useApiQuery(`/api/v1/User?${params}`, { onError: (err) => notify(err.message, 'err') })
  const page = usersQuery.data ?? usersQuery.previousData
  const users = page?.data || []
  const totalRecords = page?.totalRecords || 0
  const loading = usersQuery.loading

  const filterFields = [
    { value: 'username', label: 'Username', placeholder: 'Username contains…' },
    {
      value: 'role',
      label: 'Role',
      optionsPlaceholder: 'Any role',
      options: userTypes.map((ut) => ({ value: String(ut.id), label: ut.type }))
    },
    {
      value: 'status',
      label: 'Status',
      optionsPlaceholder: 'Any status',
      options: [
        { value: 'true', label: 'Active' },
        { value: 'false', label: 'Disabled' }
      ]
    }
  ]

  function openAddModal() {
    setSelectedUser(null)
    setUsername('')
    setPassword('')
    const defaultRole = userTypes.find((t) => t.type === 'User') || userTypes[0]
    setUserTypeId(defaultRole ? String(defaultRole.id) : '2')
    setIsActive(true)
    setDescription('')
    setModalMode('add')
  }

  function openEditModal(u) {
    setSelectedUser(u)
    setUsername(u.username)
    setUserTypeId(String(u.userTypeId))
    setIsActive(u.isActive)
    setDescription(u.description || '')
    setModalMode('edit')
  }

  function openPasswordModal(u) {
    setSelectedUser(u)
    setPassword('')
    setModalMode('password')
  }

  async function handleSubmit(e) {
    e.preventDefault()
    setSaving(true)
    try {
      if (modalMode === 'add') {
        await api.post('/api/v1/User', {
          username: username.trim(),
          password,
          userTypeId: Number(userTypeId),
          description: description.trim()
        })
        notify(`Account ${username.trim()} created`, 'ok')
      } else if (modalMode === 'edit') {
        await api.put(`/api/v1/User/${selectedUser.id}`, {
          username: username.trim(),
          userTypeId: Number(userTypeId),
          isActive,
          description: description.trim()
        })
        notify(`Changes to ${username.trim()} saved`, 'ok')
      } else if (modalMode === 'password') {
        await api.put(`/api/v1/User/${selectedUser.id}/password`, {
          password
        })
        notify(`Password of ${selectedUser.username} reset`, 'ok')
      }
      setModalMode(null)
      usersQuery.reload()
    } catch (err) {
      notify(err.message, 'err')
    } finally {
      setSaving(false)
    }
  }

  async function handleDeleteUser(u) {
    const confirmed = await confirm({
      title: `Delete user ${u.username}?`,
      message: 'Their access policies are deleted with them. Images they pushed stay in the registry.',
      confirmLabel: 'Delete user'
    })
    if (!confirmed) return
    try {
      await api.del(`/api/v1/User/${u.id}`)
      notify(`Account ${u.username} deleted`, 'ok')
      usersQuery.reload()
    } catch (err) {
      notify(err.message, 'err')
    }
  }

  const filtered = Boolean(query.value.trim())
  const roleBadge = (u) =>
    u.userType === 'Admin' ? 'purple' : u.userType === 'Service' ? 'info' : ''

  return (
    <div className="page">
      <div className="page-head">
        <div>
          <h1>Users</h1>
          <p className="sub">People and service accounts that sign in here or with docker login.</p>
        </div>
        {isAdmin && (
          <button className="primary" onClick={openAddModal}>
            <Icon name="plus" size={15} />
            New account
          </button>
        )}
      </div>

      <FilterBar
        fields={filterFields}
        field={searchBy}
        value={filterValue}
        onChange={(field, value) => {
          setSearchBy(field)
          setFilterValue(value)
        }}
        onSearch={() => {
          setQuery({ page: 1, searchBy, value: filterValue })
          usersQuery.reload()
        }}
        onClear={() => {
          setFilterValue('')
          setQuery({ ...NO_FILTER, searchBy })
        }}
      />

      <div className="card tight">
        <div className="table-wrap stackable">
          <table>
            <thead>
              <tr>
                <th>Account</th>
                <th>Role</th>
                <th>Status</th>
                <th>Last active</th>
                {isAdmin && <th className="num"><span className="visually-hidden">Actions</span></th>}
              </tr>
            </thead>
            <tbody>
              {loading && !users.length ? (
                <tr>
                  <td colSpan={isAdmin ? 5 : 4} className="empty">
                    <span className="spin" /> Loading accounts…
                  </td>
                </tr>
              ) : users.length === 0 ? (
                <tr>
                  <td colSpan={isAdmin ? 5 : 4} className="empty">
                    {filtered ? 'No account matches this search.' : 'No accounts yet.'}
                  </td>
                </tr>
              ) : (
                users.map((u) => (
                  <tr key={u.id}>
                    <td>
                      <div className="cell-title">
                        {u.username}
                        {u.id === currentUser?.id && <span className="you"> (you)</span>}
                      </div>
                      {u.description && <div className="muted user-description">{u.description}</div>}
                    </td>
                    <td data-label="Role">
                      {u.id === 1 && u.userType === 'Admin' ? (
                        <span className={`badge ${roleBadge(u)}`} title="The account created at setup. No other admin can change or delete it.">
                          First admin
                        </span>
                      ) : (
                        <span className={`badge ${roleBadge(u)}`}>{u.userType}</span>
                      )}
                    </td>
                    <td data-label="Status">
                      <span className={`status ${u.isActive ? 'ok' : 'off'}`}>
                        {u.isActive ? 'Active' : 'Disabled'}
                      </span>
                    </td>
                    <td className="muted nowrap" data-label="Last active">{formatDate(u.lastLogin)}</td>
                    {isAdmin && (
                      <td className="num">
                        <div className="actions">
                          {(u.id !== 1 || currentUser?.id === 1) && (
                            <>
                              <button className="ghost icon-btn sm" aria-label={`Edit ${u.username}`} title="Edit" onClick={() => openEditModal(u)}>
                                <Icon name="edit" size={14} />
                              </button>
                              <button className="ghost icon-btn sm" aria-label={`Reset the password of ${u.username}`} title="Reset password" onClick={() => openPasswordModal(u)}>
                                <Icon name="key" size={14} />
                              </button>
                            </>
                          )}
                          {u.id !== currentUser?.id && u.id !== 1 ? (
                            <button className="ghost danger icon-btn sm" aria-label={`Delete user ${u.username}`} title="Delete" onClick={() => handleDeleteUser(u)}>
                              <Icon name="trash" size={14} />
                            </button>
                          ) : (
                            (u.id !== 1 || currentUser?.id === 1) && <span className="icon-btn-space" aria-hidden="true" />
                          )}
                        </div>
                      </td>
                    )}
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
          noun={['account', 'accounts']}
          onPageChange={(next) => setQuery((q) => ({ ...q, page: next }))}
        />
      </div>

      {modalMode && (
        <Modal
          title={
            modalMode === 'add'
              ? 'New account'
              : modalMode === 'edit'
                ? `Edit ${selectedUser?.username}`
                : `Reset the password of ${selectedUser?.username}`
          }
          onClose={() => setModalMode(null)}
          onSubmit={handleSubmit}
        >
          {modalMode === 'password' ? (
            <label className="field">
              New password
              <input
                type="password"
                required
                minLength={8}
                data-autofocus
                autoComplete="new-password"
                value={password}
                onChange={(e) => setPassword(e.target.value)}
              />
              <span className="field-hint">{PASSWORD_HINT}</span>
            </label>
          ) : (
            <>
              <div className="form-grid-2">
                <label className="field">
                  Username
                  <input
                    type="text"
                    required
                    data-autofocus
                    autoComplete="off"
                    spellCheck={false}
                    value={username}
                    onChange={(e) => setUsername(e.target.value)}
                    placeholder="ci-deployer"
                  />
                </label>
                <label className="field">
                  Role
                  <select
                    value={userTypeId}
                    onChange={(e) => setUserTypeId(e.target.value)}
                    disabled={modalMode === 'edit' && (selectedUser?.id === 1 || selectedUser?.id === currentUser?.id)}
                  >
                    {userTypes.map((ut) => (
                      <option key={ut.id} value={ut.id}>{ut.type}</option>
                    ))}
                  </select>
                </label>
              </div>

              <label className="field">
                <span>Description <span className="field-optional">(optional)</span></span>
                <textarea
                  rows={2}
                  maxLength={500}
                  value={description}
                  onChange={(e) => setDescription(e.target.value)}
                  placeholder="Who or what it is for, for example the CI deployer of team-a"
                />
              </label>

              {modalMode === 'add' && (
                <label className="field">
                  Password
                  <input
                    type="password"
                    required
                    minLength={8}
                    autoComplete="new-password"
                    value={password}
                    onChange={(e) => setPassword(e.target.value)}
                  />
                  <span className="field-hint">{PASSWORD_HINT}</span>
                </label>
              )}

              {modalMode === 'edit' && (
                <label className="row check-toggle">
                  <input
                    type="checkbox"
                    checked={isActive}
                    disabled={selectedUser?.id === 1 || selectedUser?.id === currentUser?.id}
                    onChange={(e) => setIsActive(e.target.checked)}
                  />
                  <span>Active: can sign in here and with docker login</span>
                </label>
              )}
            </>
          )}

          <div className="modal-foot">
            <button type="button" className="ghost" onClick={() => setModalMode(null)}>
              Cancel
            </button>
            <button type="submit" className="primary" disabled={saving}>
              {saving ? <span className="spin" /> : modalMode === 'add' ? 'Create account' : modalMode === 'edit' ? 'Save changes' : 'Reset password'}
            </button>
          </div>
        </Modal>
      )}
      {confirmDialog}
    </div>
  )
}
