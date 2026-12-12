import { useState } from 'react'
import { api, formatDate } from '../api'
import Icon from '../components/Icon'
import Modal from '../components/Modal'
import { useApiQuery } from '../hooks/useApiQuery'

export default function ProfilePage({ notify }) {
  const profileQuery = useApiQuery('/api/v1/User/me')
  const profile = profileQuery.data
  const loadingProfile = profileQuery.loading

  const [showPasswordModal, setShowPasswordModal] = useState(false)
  const [currentPassword, setCurrentPassword] = useState('')
  const [newPassword, setNewPassword] = useState('')
  const [savingPassword, setSavingPassword] = useState(false)

  function openPasswordModal() {
    setCurrentPassword('')
    setNewPassword('')
    setShowPasswordModal(true)
  }

  async function handleChangePassword(e) {
    e.preventDefault()
    setSavingPassword(true)
    try {
      await api.put('/api/v1/User/me/password', {
        currentPassword,
        password: newPassword
      })
      setCurrentPassword('')
      setNewPassword('')
      setShowPasswordModal(false)
      notify('Password changed', 'ok')
    } catch (err) {
      notify(err.message, 'err')
    } finally {
      setSavingPassword(false)
    }
  }

  const host = window.location.host || 'registry.example.com'
  const loginCommand = `docker login ${host} -u ${profile?.username || 'your-username'}`

  async function copyLogin() {
    try {
      await navigator.clipboard.writeText(loginCommand)
      notify('Login command copied', 'ok')
    } catch {
      notify('Could not copy the login command', 'err')
    }
  }

  return (
    <div className="page">
      <div className="page-head">
        <div>
          <h1>My account</h1>
        </div>
        <button onClick={openPasswordModal}>
          <Icon name="key" size={15} />
          Change password
        </button>
      </div>

      <div className="grid profile-card">
        <section className="card">
          <h2>Account</h2>
          {loadingProfile ? (
            <div className="empty"><span className="spin" /></div>
          ) : (
            <dl className="facts">
              <div>
                <dt>Username</dt>
                <dd className="cell-title">{profile?.username}</dd>
              </div>
              <div>
                <dt>Role</dt>
                <dd>{profile?.userType}</dd>
              </div>
              <div>
                <dt>Created</dt>
                <dd>{formatDate(profile?.createdAt)}</dd>
              </div>
              <div>
                <dt>Last sign-in</dt>
                <dd>{formatDate(profile?.lastLogin)}</dd>
              </div>
            </dl>
          )}
        </section>

        <section className="card">
          <h2>Use the registry from a terminal</h2>
          <p className="muted note mb-8">
            Sign in once with your username and password; Docker keeps the login for later pulls and pushes.
          </p>
          <div className="code-bar">
            <code><span className="prompt" aria-hidden="true">$</span>{loginCommand}</code>
            <button className="sm" onClick={copyLogin}>
              <Icon name="copy" size={13} /> Copy
            </button>
          </div>
        </section>
      </div>

      {showPasswordModal && (
        <Modal
          title="Change password"
          onClose={() => setShowPasswordModal(false)}
          onSubmit={handleChangePassword}
        >
          <p className="muted note">
            The same password signs you in here and with <code>docker login</code>.
          </p>

          <label className="field">
            Current password
            <input
              type="password"
              required
              data-autofocus
              autoComplete="current-password"
              value={currentPassword}
              onChange={(e) => setCurrentPassword(e.target.value)}
            />
          </label>

          <label className="field">
            New password
            <input
              type="password"
              required
              minLength={8}
              autoComplete="new-password"
              value={newPassword}
              onChange={(e) => setNewPassword(e.target.value)}
            />
            <span className="field-hint">
              8–64 characters with upper- and lowercase letters, a number and a symbol. Common passwords and ones
              containing your username are refused.
            </span>
          </label>

          <div className="modal-foot">
            <button type="button" className="ghost" onClick={() => setShowPasswordModal(false)}>
              Cancel
            </button>
            <button type="submit" className="primary" disabled={savingPassword}>
              {savingPassword ? <span className="spin" /> : 'Change password'}
            </button>
          </div>
        </Modal>
      )}
    </div>
  )
}
