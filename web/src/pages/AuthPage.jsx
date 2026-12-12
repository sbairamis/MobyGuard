import { useState } from 'react'
import { api } from '../api'

export default function AuthPage({ setupRequired, onAuthenticated, notify }) {
  const [username, setUsername] = useState('')
  const [password, setPassword] = useState('')
  const [setupToken, setSetupToken] = useState('')
  const [setupTokenVerified, setTokenVerified] = useState(false)
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState('')

  // A verified setup token only matters while setup is still required.
  const tokenVerified = setupRequired && setupTokenVerified

  async function handleSubmit(e) {
    e.preventDefault()
    setError('')
    setLoading(true)
    try {
      if (setupRequired && !tokenVerified) {
        await api.post('/api/v1/User/verify-setup-token', {
          setupToken: setupToken.trim()
        })
        setTokenVerified(true)
      } else if (setupRequired && tokenVerified) {
        const res = await api.post('/api/v1/User/setup', {
          username: username.trim(),
          password,
          setupToken: setupToken.trim()
        })
        notify('Admin account created', 'ok')
        onAuthenticated(res)
      } else {
        const res = await api.post('/api/v1/User/login', {
          username: username.trim(),
          password
        })
        onAuthenticated(res)
      }
    } catch (err) {
      setError(err.message)
    } finally {
      setLoading(false)
    }
  }

  return (
    <div className="auth-wrap">
      <form className="auth-card" onSubmit={handleSubmit}>
        <div className="brand compact auth-brand">
          <div className="brand-logo lg">
            <img src="/logo.png" alt="MobyGuard" />
          </div>
          <div className="brand-text">
            <b>MobyGuard</b>
            <span>{setupRequired ? `First-time setup, step ${tokenVerified ? 2 : 1} of 2` : 'Docker registry access'}</span>
          </div>
        </div>

        {setupRequired && !tokenVerified && (
          <p className="sub">
            Paste the one-time setup token from the MobyGuard container log, for example with{' '}
            <code>docker logs mobyguard</code>.
          </p>
        )}

        {setupRequired && tokenVerified && (
          <p className="sub">
            Token accepted. Create the first admin account. It can sign in here and with docker login, and no other
            admin can delete it.
          </p>
        )}

        {error && (
          <div className="alert-banner-err" role="alert">
            {error}
          </div>
        )}

        {setupRequired && !tokenVerified ? (
          <label className="field">
            Setup token
            <input
              type="password"
              required
              autoFocus
              autoComplete="one-time-code"
              spellCheck={false}
              value={setupToken}
              onChange={(e) => setSetupToken(e.target.value)}
            />
            <span className="field-hint">MobyGuard prints it once, when it starts without any account.</span>
          </label>
        ) : (
          <>
            <label className="field">
              Username
              <input
                type="text"
                required
                autoFocus
                autoComplete="username"
                autoCapitalize="none"
                spellCheck={false}
                value={username}
                onChange={(e) => setUsername(e.target.value)}
              />
            </label>

            <label className="field">
              Password
              <input
                type="password"
                required
                minLength={setupRequired ? 8 : 1}
                autoComplete={setupRequired ? 'new-password' : 'current-password'}
                value={password}
                onChange={(e) => setPassword(e.target.value)}
              />
              {setupRequired && (
                <span className="field-hint">
                  8–64 characters with upper- and lowercase letters, a number and a symbol. No spaces.
                </span>
              )}
            </label>
          </>
        )}

        <button type="submit" className="primary auth-submit" disabled={loading}>
          {loading ? (
            <span className="spin" />
          ) : setupRequired && !tokenVerified ? (
            'Verify token'
          ) : setupRequired ? (
            'Create admin and sign in'
          ) : (
            'Sign in'
          )}
        </button>
      </form>
    </div>
  )
}
