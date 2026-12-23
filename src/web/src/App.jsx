import { useEffect, useRef, useState } from 'react'
import { api, loadSession, saveSession } from './api'
import Icon from './components/Icon'
import AuthPage from './pages/AuthPage'
import RegistryPage from './pages/RegistryPage'
import RetentionPoliciesPage from './pages/RetentionPoliciesPage'
import WebhooksPage from './pages/WebhooksPage'
import PermissionsPage from './pages/PermissionsPage'
import UsersPage from './pages/UsersPage'
import AuditLogsPage from './pages/AuditLogsPage'
import ProfilePage from './pages/ProfilePage'

export default function App() {
  const [ready, setReady] = useState(false)
  // Set when MobyGuard did not answer at startup; each new attempt runs the startup checks again.
  const [startupFailed, setStartupFailed] = useState(false)
  const [startupAttempt, setStartupAttempt] = useState(0)
  const [setupRequired, setSetupRequired] = useState(false)
  const [version, setVersion] = useState('')
  const [user, setUser] = useState(() => loadSession())
  const [route, setRoute] = useState(() => window.location.hash.slice(1) || '/')
  const [sidebarOpen, setSidebarOpen] = useState(false)
  const menuButtonRef = useRef(null)
  const sidebarRef = useRef(null)
  // Until the user picks a theme, follow the operating system's light or dark setting.
  const [theme, setTheme] = useState(
    () => localStorage.getItem('mobyguard_theme') || (window.matchMedia?.('(prefers-color-scheme: light)').matches ? 'light' : 'dark')
  )
  const [toasts, setToasts] = useState([])

  function dismissToast(id) {
    setToasts((prev) => prev.filter((t) => t.id !== id))
  }

  // Errors stay twice as long as confirmations: they usually say what to fix.
  function notify(message, type = 'info') {
    const id = Date.now() + Math.random()
    setToasts((prev) => [...prev, { id, message, type }])
    setTimeout(() => dismissToast(id), type === 'err' ? 8000 : 4000)
  }

  useEffect(() => {
    document.documentElement.setAttribute('data-theme', theme)
  }, [theme])

  // On phones the menu opens over the page: focus moves into it, Escape closes it and gives focus back to the menu
  // button, and it closes when the window grows wide enough to show the sidebar.
  useEffect(() => {
    if (!sidebarOpen) return
    sidebarRef.current?.querySelector('nav a')?.focus()
    const wide = window.matchMedia('(min-width: 861px)')
    const menuButton = menuButtonRef.current
    let closedWithEscape = false
    function onKeyDown(e) {
      if (e.key !== 'Escape') return
      closedWithEscape = true
      setSidebarOpen(false)
    }
    function onResize() {
      if (wide.matches) setSidebarOpen(false)
    }
    document.addEventListener('keydown', onKeyDown)
    wide.addEventListener('change', onResize)
    return () => {
      document.removeEventListener('keydown', onKeyDown)
      wide.removeEventListener('change', onResize)
      // Runs once the page is no longer inert, so the button can take focus.
      if (closedWithEscape) menuButton?.focus()
    }
  }, [sidebarOpen])

  function chooseTheme(next) {
    localStorage.setItem('mobyguard_theme', next)
    setTheme(next)
  }

  useEffect(() => {
    if (!user || setupRequired) {
      document.title = setupRequired ? 'Set up | MobyGuard' : 'Sign in | MobyGuard'
      return
    }
    const titles = {
      '/': 'Images | MobyGuard',
      '/retention': 'Retention policies | MobyGuard',
      '/webhooks': 'Notifications | MobyGuard',
      '/permissions': 'Access policies | MobyGuard',
      '/users': 'Users | MobyGuard',
      '/audit': 'Audit log | MobyGuard',
      '/profile': 'My account | MobyGuard'
    }
    const matched = Object.keys(titles).find((p) => p !== '/' && route.startsWith(p))
    document.title = titles[matched] || titles['/'] || 'MobyGuard'
  }, [user, setupRequired, route])

  useEffect(() => {
    const onHash = () => {
      setRoute(window.location.hash.slice(1) || '/')
      setSidebarOpen(false)
    }
    const onUnauth = () => setUser(null)
    window.addEventListener('hashchange', onHash)
    window.addEventListener('mobyguard:unauthorized', onUnauth)
    return () => {
      window.removeEventListener('hashchange', onHash)
      window.removeEventListener('mobyguard:unauthorized', onUnauth)
    }
  }, [])

  useEffect(() => {
    async function init() {
      try {
        const status = await api.get('/api/v1/User/setup-status')
        if (status?.apiVersion) {
          setVersion(status.apiVersion)
        }
        if (status?.setupRequired) {
          setSetupRequired(true)
          saveSession(null)
          setUser(null)
          setReady(true)
          return
        }
        const existing = loadSession()
        if (existing?.id) {
          const me = await api.get('/api/v1/User/me')
          const current = { id: me.id, username: me.username, userType: me.userType }
          saveSession(current)
          setUser(current)
        }
      } catch (err) {
        // Only an answer that the session or the account is gone signs the user out. A request that failed
        // (MobyGuard restarting, a dropped connection, a reload that cut it short) says nothing about the session,
        // so it is kept and the user can try again.
        if (err.status === 401 || err.status === 404) {
          saveSession(null)
          setUser(null)
        } else {
          setStartupFailed(true)
        }
      } finally {
        setReady(true)
      }
    }
    init()
  }, [startupAttempt])

  function retryStartup() {
    setStartupFailed(false)
    setReady(false)
    setStartupAttempt((n) => n + 1)
  }

  function handleAuthenticated(loginResponse) {
    saveSession(loginResponse)
    setSetupRequired(false)
    setUser(loginResponse)
  }

  async function handleLogout() {
    try {
      await api.post('/api/v1/User/logout')
    } catch {
      // Signed out locally either way; the session cookie expires on its own.
    }
    saveSession(null)
    setUser(null)
  }

  if (!ready) {
    return (
      <div className="app-loading">
        <span className="spin" />
      </div>
    )
  }

  if (startupFailed) {
    return (
      <div className="auth-wrap">
        <div className="auth-card" role="alert">
          <div className="brand compact auth-brand">
            <div className="brand-logo lg">
              <img src="/logo.svg" alt="" />
            </div>
            <div className="brand-text">
              <h1 className="auth-title">MobyGuard did not answer</h1>
            </div>
          </div>
          <p className="sub">It may be starting or restarting. Try again in a moment.</p>
          <button type="button" className="primary auth-submit" onClick={retryStartup}>
            Try again
          </button>
        </div>
      </div>
    )
  }

  if (!user || setupRequired) {
    return (
      <>
        <AuthPage
          setupRequired={setupRequired}
          onAuthenticated={handleAuthenticated}
          notify={notify}
        />
        <ToastStack toasts={toasts} onDismiss={dismissToast} />
      </>
    )
  }

  const isAdmin = user.userType === 'Admin'

  const navItems = [
    { section: 'Registry' },
    { path: '/', label: 'Images', icon: 'box' },
    ...(isAdmin
      ? [
          { path: '/retention', label: 'Retention policies', icon: 'layers' },
          { path: '/webhooks', label: 'Notifications', icon: 'bell' }
        ]
      : []),
    { section: 'Access control' },
    { path: '/permissions', label: isAdmin ? 'Access policies' : 'My access', icon: 'shield' },
    ...(isAdmin
      ? [
          { path: '/users', label: 'Users', icon: 'users' },
          { path: '/audit', label: 'Audit log', icon: 'logs' }
        ]
      : []),
    { section: 'Account' },
    { path: '/profile', label: 'My account', icon: 'user' }
  ]

  let PageComponent = RegistryPage
  if (isAdmin && route.startsWith('/retention')) PageComponent = RetentionPoliciesPage
  else if (isAdmin && route.startsWith('/webhooks')) PageComponent = WebhooksPage
  else if (route.startsWith('/permissions')) PageComponent = PermissionsPage
  else if (isAdmin && route.startsWith('/users')) PageComponent = UsersPage
  else if (isAdmin && route.startsWith('/audit')) PageComponent = AuditLogsPage
  else if (route.startsWith('/profile')) PageComponent = ProfilePage

  const initials = (user.username || 'U').slice(0, 2).toUpperCase()

  return (
    <div className="shell">
      <div
        className={`sidebar-backdrop ${sidebarOpen ? 'open' : ''}`}
        onClick={() => setSidebarOpen(false)}
      />

      <aside ref={sidebarRef} className={sidebarOpen ? 'open' : ''}>
        <div className="brand">
          <div className="brand-logo">
            <img src="/logo.svg" alt="" />
          </div>
          <div className="brand-text">
            <b>MobyGuard</b>
          </div>
        </div>

        <nav aria-label="Main navigation">
          {navItems.map((item, idx) =>
            item.section ? (
              <div key={idx} className="nav-section">{item.section}</div>
            ) : (
              <a
                key={item.path}
                href={`#${item.path}`}
                className={route === item.path ? 'active' : ''}
                aria-current={route === item.path ? 'page' : undefined}
                onClick={() => setSidebarOpen(false)}
              >
                <Icon name={item.icon} size={17} />
                <span>{item.label}</span>
              </a>
            )
          )}
        </nav>

        <div className="sidebar-footer">
          <div className="avatar">{initials}</div>
          <div className="who">
            <b>{user.username}</b>
            <span>{user.userType}</span>
          </div>
          <button
            className="ghost icon-btn sm"
            aria-label={theme === 'dark' ? 'Use the light theme' : 'Use the dark theme'}
            title={theme === 'dark' ? 'Use the light theme' : 'Use the dark theme'}
            onClick={() => chooseTheme(theme === 'dark' ? 'light' : 'dark')}
          >
            <Icon name={theme === 'dark' ? 'sun' : 'moon'} size={15} />
          </button>
          <button
            className="ghost icon-btn sm"
            aria-label="Sign out"
            title="Sign out"
            onClick={handleLogout}
          >
            <Icon name="logout" size={15} />
          </button>
        </div>
      </aside>

      <main inert={sidebarOpen}>
        <div className="mobile-topbar">
          <div className="brand compact">
            <div className="brand-logo sm">
              <img src="/logo.svg" alt="" />
            </div>
            <b>MobyGuard</b>
          </div>
          <button
            ref={menuButtonRef}
            type="button"
            className="ghost icon-btn sm"
            aria-label={sidebarOpen ? 'Close the menu' : 'Open the menu'}
            aria-expanded={sidebarOpen}
            onClick={() => setSidebarOpen((prev) => !prev)}
          >
            <Icon name={sidebarOpen ? 'close' : 'menu'} size={17} />
          </button>
        </div>

        <PageComponent user={user} notify={notify} />
        <footer className="app-footer">
          <span>MobyGuard</span>
          {version && <span className="mono">{version}</span>}
        </footer>
      </main>

      <ToastStack toasts={toasts} onDismiss={dismissToast} />
    </div>
  )
}

// Confirmations are announced politely; errors interrupt, because they usually need action.
function ToastStack({ toasts, onDismiss }) {
  return (
    <div className="toast-stack">
      {toasts.map((t) => (
        <div key={t.id} className={`toast ${t.type}`} role={t.type === 'err' ? 'alert' : 'status'}>
          <span>{t.message}</span>
          <button type="button" className="ghost icon-btn sm" aria-label="Dismiss" onClick={() => onDismiss(t.id)}>
            <Icon name="close" size={14} />
          </button>
        </div>
      ))}
    </div>
  )
}
