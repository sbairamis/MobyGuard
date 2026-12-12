import { useEffect, useState } from 'react'
import { api, formatDate } from '../api'
import FilterBar from '../components/FilterBar'
import Icon from '../components/Icon'
import Pagination from '../components/Pagination'
import { useApiQuery } from '../hooks/useApiQuery'

const PAGE_SIZE = 15
const NO_FILTER = { page: 1, searchBy: '0', value: '' }

export default function UsersPage({ user: currentUser, notify }) {
  const isAdmin = currentUser?.userType === 'Admin'

  // The filter as edited in the bar, and the one the table shows (applied on Search).
  const [searchBy, setSearchBy] = useState('0')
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
    { value: 'username', label: 'By Username', placeholder: 'Enter username…' },
    {
      value: 'role',
      label: 'By Role',
      optionsPlaceholder: 'Select role…',
      options: userTypes.map((ut) => ({ value: String(ut.id), label: ut.type }))
    },
    {
      value: 'status',
      label: 'By Status',
      optionsPlaceholder: 'Select status…',
      options: [
        { value: 'true', label: 'Active' },
        { value: 'false', label: 'Disabled' }
      ]
    }
  ]

  useEffect(() => {
    if (!modalMode) return
    function onKeyDown(e) {
      if (e.key === 'Escape') setModalMode(null)
    }
    window.addEventListener('keydown', onKeyDown)
    return () => window.removeEventListener('keydown', onKeyDown)
  }, [modalMode])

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
        notify(`User "${username}" created.`, 'ok')
      } else if (modalMode === 'edit') {
        await api.put(`/api/v1/User/${selectedUser.id}`, {
          username: username.trim(),
          userTypeId: Number(userTypeId),
          isActive,
          description: description.trim()
        })
        notify(`User "${username}" updated.`, 'ok')
      } else if (modalMode === 'password') {
        await api.put(`/api/v1/User/${selectedUser.id}/password`, {
          password
        })
        notify(`Password reset for "${selectedUser.username}".`, 'ok')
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
    if (!window.confirm(`Delete user "${u.username}" and all of their repository permission policies?`)) {
      return
    }
    try {
      await api.del(`/api/v1/User/${u.id}`)
      notify(`User "${u.username}" deleted.`, 'ok')
      usersQuery.reload()
    } catch (err) {
      notify(err.message, 'err')
    }
  }

  return (
    <div className="page">
      <div className="page-head">
        <div>
          <h1>Users</h1>
        </div>
        {isAdmin && (
          <button className="primary" onClick={openAddModal}>
            <Icon name="plus" size={15} />
            Create Account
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
          setSearchBy('0')
          setFilterValue('')
          setQuery(NO_FILTER)
        }}
      />

      <div className="card tight">
        <div className="table-wrap">
          <table>
            <thead>
              <tr>
                <th>ID</th>
                <th>Username</th>
                <th>Role</th>
                <th>Status</th>
                <th>Last Login / Token</th>
                {isAdmin && <th className="num">Actions</th>}
              </tr>
            </thead>
            <tbody>
              {loading ? (
                <tr>
                  <td colSpan={isAdmin ? 6 : 5} className="empty">
                    <span className="spin" /> Loading accounts…
                  </td>
                </tr>
              ) : users.length === 0 ? (
                <tr>
                  <td colSpan={isAdmin ? 6 : 5} className="empty">
                    No users found.
                  </td>
                </tr>
              ) : (
                users.map((u) => (
                  <tr key={u.id}>
                    <td className="mono muted">#{u.id}</td>
                    <td>
                      <b>{u.username}</b>
                      {u.description && <div className="muted user-description">{u.description}</div>}
                    </td>
                    <td>
                      <span className={`badge ${
                        u.userType === 'Admin' ? 'accent' : u.userType === 'Service' ? 'purple' : 'info'
                      }`}>
                        {u.id === 1 && u.userType === 'Admin' ? 'Root Admin' : u.userType}
                      </span>
                    </td>
                    <td>
                      <span className={`badge ${u.isActive ? 'ok' : 'err'}`}>
                        {u.isActive ? 'Active' : 'Disabled'}
                      </span>
                    </td>
                    <td className="muted">{formatDate(u.lastLogin)}</td>
                    {isAdmin && (
                      <td className="num">
                        <div className="actions">
                          {(u.id !== 1 || currentUser?.id === 1) && (
                            <>
                              <button className="sm" title="Edit user" onClick={() => openEditModal(u)}>
                                <Icon name="edit" size={13} /> Edit
                              </button>
                              <button className="sm" title="Reset password" onClick={() => openPasswordModal(u)}>
                                <Icon name="key" size={13} /> Password
                              </button>
                            </>
                          )}
                          {u.id !== currentUser?.id && u.id !== 1 && (
                            <button className="danger sm" aria-label={`Delete user ${u.username}`} title="Delete user" onClick={() => handleDeleteUser(u)}>
                              <Icon name="trash" size={13} />
                            </button>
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
          noun="accounts"
          onPageChange={(next) => setQuery((q) => ({ ...q, page: next }))}
        />
      </div>

      {modalMode && (
        <div className="modal-backdrop" onClick={() => setModalMode(null)}>
          <form className="modal" role="dialog" aria-modal="true" onClick={(e) => e.stopPropagation()} onSubmit={handleSubmit}>
            <div className="modal-head">
              <h2>
                {modalMode === 'add' && 'Create User / Service Account'}
                {modalMode === 'edit' && `Edit Account: ${selectedUser?.username}`}
                {modalMode === 'password' && `Reset Password: ${selectedUser?.username}`}
              </h2>
              <button type="button" className="ghost icon-btn sm" aria-label="Close modal" onClick={() => setModalMode(null)}>
                <Icon name="close" size={15} />
              </button>
            </div>

            {modalMode === 'password' ? (
              <label className="field">
                New Password
                <input
                  type="password"
                  required
                  minLength={8}
                  autoFocus
                  autoComplete="new-password"
                  value={password}
                  onChange={(e) => setPassword(e.target.value)}
                  placeholder="Enter new password…"
                />
                <span className="field-hint">
                  Must be 8–64 characters with uppercase, lowercase, number, and symbol.
                </span>
              </label>
            ) : (
              <>
                <div className="form-grid-2">
                  <label className="field">
                    Username
                    <input
                      type="text"
                      required
                      autoComplete="off"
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
                  Description <span className="field-optional">(optional)</span>
                  <textarea
                    rows={2}
                    maxLength={500}
                    value={description}
                    onChange={(e) => setDescription(e.target.value)}
                    placeholder="Who or what this account is for, e.g. CI deployer for team-a"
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
                    <span className="field-hint">
                      Must be 8–64 characters with uppercase, lowercase, number, and symbol.
                    </span>
                  </label>
                )}

                {modalMode === 'edit' && (
                  <label className="row" style={{ gap: 8, cursor: 'pointer' }}>
                    <input
                      type="checkbox"
                      checked={isActive}
                      disabled={selectedUser?.id === 1 || selectedUser?.id === currentUser?.id}
                      onChange={(e) => setIsActive(e.target.checked)}
                      style={{ width: 16, height: 16 }}
                    />
                    <span>Account is Active (allowed to authenticate)</span>
                  </label>
                )}
              </>
            )}

            <div className="modal-foot">
              <button type="button" className="ghost" onClick={() => setModalMode(null)}>
                Cancel
              </button>
              <button type="submit" className="primary" disabled={saving}>
                {saving ? <span className="spin" /> : 'Save'}
              </button>
            </div>
          </form>
        </div>
      )}
    </div>
  )
}
