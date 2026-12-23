import { useState } from 'react'
import { api } from '../api'
import Field from '../components/Field'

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
            <img src="/logo.svg" alt="" />
          </div>
          <div className="brand-text">
            <h1 className="auth-title">MobyGuard</h1>
            <span>{setupRequired ? `First-time setup, step ${tokenVerified ? 2 : 1} of 2` : 'Docker registry access'}</span>
          </div>
        </div>

        {setupRequired && !tokenVerified && (
          <p className="sub">
            Paste the one-time setup token from the MobyGuard log:{' '}
            <code>docker compose logs mobyguard | grep -A1 "Setup token"</code>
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
          <Field label="Setup token" hint="MobyGuard prints it once, when it starts without any account.">
            <input
              type="password"
              required
              autoFocus
              autoComplete="one-time-code"
              spellCheck={false}
              value={setupToken}
              onChange={(e) => setSetupToken(e.target.value)}
            />
          </Field>
        ) : (
          <>
            <Field label="Username">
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
            </Field>

            <Field
              label="Password"
              hint={setupRequired && '8–64 characters with upper- and lowercase letters, a number and a symbol. No spaces.'}
            >
              <input
                type="password"
                required
                minLength={setupRequired ? 8 : 1}
                autoComplete={setupRequired ? 'new-password' : 'current-password'}
                value={password}
                onChange={(e) => setPassword(e.target.value)}
              />
            </Field>
          </>
        )}

        <button type="submit" className="primary auth-submit" disabled={loading}>
          {loading && <span className="spin" aria-hidden="true" />}
          {setupRequired && !tokenVerified ? 'Verify token' : setupRequired ? 'Create admin and sign in' : 'Sign in'}
        </button>
      </form>
    </div>
  )
}
