import { useState } from 'react'
import { api, formatBytes, formatCount, formatDate, PULL_COUNT_HINT } from '../api'
import Icon from '../components/Icon'
import { useApiQuery } from '../hooks/useApiQuery'
import { useConfirm } from '../hooks/useConfirm'

export default function RegistryPage({ user, notify }) {
  const isAdmin = user?.userType === 'Admin'
  const host = window.location.host || 'registry.yourcompany.com'
  const notifyError = (err) => notify(err.message, 'err')

  const [repoSearch, setRepoSearch] = useState('')
  // What the user picked. Until they pick, the first repository and its "latest" (or first) tag are shown.
  const [selection, setSelection] = useState({ repo: null, ref: null, platform: null })
  // Set by Refresh Registry and after a delete: skip MobyGuard's short-lived cache of the catalog and of the tags.
  const [refreshCatalog, setRefreshCatalog] = useState(false)
  const [refreshTagsOf, setRefreshTagsOf] = useState(null)
  const [confirm, confirmDialog] = useConfirm()

  // Every answer is matched to what was asked for: on a slow registry, an earlier repository's tags or an earlier
  // tag's manifest can arrive after the one clicked since, and must not show (or offer to delete the wrong
  // repository's tags) under the selected repository's name.
  const reposQuery = useApiQuery(`/api/v1/Registry/repositories${refreshCatalog ? '?refresh=true' : ''}`)
  const repos = (reposQuery.data ?? reposQuery.previousData) || []
  const loadingRepos = reposQuery.loading
  const repoError = reposQuery.error?.message || ''

  const selectedRepo = repos.find((r) => r.name === selection.repo) ?? repos[0] ?? null

  const tagsQuery = useApiQuery(
    selectedRepo
      ? `/api/v1/Registry/tags?repositoryName=${encodeURIComponent(selectedRepo.name)}` +
          (refreshTagsOf === selectedRepo.name ? '&refresh=true' : '')
      : null,
    { onError: notifyError }
  )
  const tagsData = tagsQuery.data
  const loadingTags = tagsQuery.loading
  const tags = tagsData?.tags || []
  const tagPulls = Object.fromEntries((tagsData?.tagPulls || []).map((t) => [t.tag, t]))

  const pickedRef = selection.repo === selectedRepo?.name ? selection.ref : null
  const selectedRef = pickedRef ?? (tags.includes('latest') ? 'latest' : tags[0]) ?? null
  const platformDigest = pickedRef ? selection.platform : null

  const manifestQuery = useApiQuery(
    selectedRepo && selectedRef
      ? `/api/v1/Registry/manifest?repositoryName=${encodeURIComponent(selectedRepo.name)}` +
          `&reference=${encodeURIComponent(selectedRef)}` +
          (platformDigest ? `&platformDigest=${encodeURIComponent(platformDigest)}` : '')
      : null,
    { onError: notifyError }
  )
  const manifest = manifestQuery.data
  const loadingManifest = manifestQuery.loading

  const gcQuery = useApiQuery(isAdmin ? '/api/v1/Registry/garbage-collection' : null)
  const gcStatus = gcQuery.data ?? gcQuery.previousData

  function selectRepository(repo) {
    setRefreshTagsOf(null)
    setSelection({ repo: repo.name, ref: null, platform: null })
  }

  function selectTagOrDigest(reference, platform = null) {
    setSelection({ repo: selectedRepo.name, ref: reference, platform })
  }

  // Reloads the selected repository's tags from the registry and shows its default tag again.
  function reloadSelectedRepository() {
    setRefreshTagsOf(selectedRepo.name)
    setSelection({ repo: selectedRepo.name, ref: null, platform: null })
    tagsQuery.reload()
    manifestQuery.reload()
  }

  function refreshRegistry() {
    setRefreshCatalog(true)
    reposQuery.reload()
    if (selectedRepo) {
      reloadSelectedRepository()
    }
  }

  async function handleAcknowledgeGc() {
    try {
      await api.post('/api/v1/Registry/garbage-collection/acknowledge', {})
      gcQuery.reload()
      notify('Garbage collection marked as completed', 'ok')
    } catch (err) {
      notify(err.message, 'err')
    }
  }

  async function handleDeleteManifest(reference) {
    if (!selectedRepo) return
    const confirmed = await confirm({
      title: `Delete ${selectedRepo.name}:${reference}?`,
      message: 'The image is deleted from the registry. On registry:3, every tag that points to the same sha256 digest is deleted with it.',
      confirmLabel: 'Delete'
    })
    if (!confirmed) return
    try {
      await api.del(
        `/api/v1/Registry/manifest?repositoryName=${encodeURIComponent(selectedRepo.name)}&reference=${encodeURIComponent(reference)}`
      )
      notify(`Deleted ${selectedRepo.name}:${reference}`, 'ok')
      reloadSelectedRepository()
      gcQuery.reload()
    } catch (err) {
      notify(err.message, 'err')
    }
  }

  async function copyText(text, label) {
    try {
      await navigator.clipboard.writeText(text)
      notify(`${label} copied`, 'ok')
    } catch {
      notify(`Could not copy ${label.toLowerCase()}`, 'err')
    }
  }

  const filteredRepos = repos.filter((r) =>
    r.name.toLowerCase().includes(repoSearch.trim().toLowerCase())
  )

  return (
    <div className="page">
      <div className="page-head">
        <div>
          <h1>Registry Images & Tags</h1>
        </div>
        <button onClick={refreshRegistry} disabled={loadingRepos}>
          <Icon name="refresh" size={15} />
          Refresh Registry
        </button>
      </div>

      {repoError && (
        <div className="card alert-card warn" role="alert">
          <div className="row" style={{ justifyContent: 'space-between' }}>
            <div>
              <b style={{ color: 'var(--warn)' }}>Upstream Docker Registry Notice</b>
              <p className="muted" style={{ margin: '4px 0 0', fontSize: 13 }}>{repoError}</p>
            </div>
            <button className="sm" onClick={refreshRegistry}>Retry</button>
          </div>
        </div>
      )}

      {isAdmin && gcStatus?.pendingDeletedManifestsCount > 0 && (
        <div className="card alert-card">
          <div className="row" style={{ justifyContent: 'space-between', flexWrap: 'wrap', gap: 12 }}>
            <div>
              <b>Storage Garbage Collection Pending ({gcStatus.pendingDeletedManifestsCount} deleted manifest{gcStatus.pendingDeletedManifestsCount === 1 ? '' : 's'})</b>
              <p className="muted" style={{ margin: '4px 0 0', fontSize: 13 }}>
                Deleting tags unlinks manifest references in Docker Registry. Run garbage collection on the registry container to reclaim disk blocks.
              </p>
              <p className="muted" style={{ margin: '4px 0 0', fontSize: 13 }}>
                Stop pushes first (stop the registry, or set it to read-only mode): blobs uploaded while GC runs can be
                deleted. Do not add <code>--delete-untagged</code>: it removes unattached signatures and SBOMs, and on
                registry:2 it also deletes the platform images of every multi-arch tag.
              </p>
            </div>
            <div className="row" style={{ gap: 8 }}>
              {(gcStatus.commands?.length ? gcStatus.commands : [{ registry: 'GC', command: gcStatus.recommendedCommand }]).map((c) => (
                <button
                  key={c.registry}
                  className="sm"
                  title={c.command}
                  onClick={() => copyText(c.command, `${c.registry} GC command`)}
                >
                  <Icon name="copy" size={13} /> Copy {c.registry} command
                </button>
              ))}
              {isAdmin && (
                <button className="primary sm" onClick={handleAcknowledgeGc}>
                  Mark GC Completed
                </button>
              )}
            </div>
          </div>
        </div>
      )}

      <div className="registry-grid">
        {/* Column 1: Repositories */}
        <div className="card tight">
          <div className="panel-head">
            <div className="row" style={{ justifyContent: 'space-between', marginBottom: 8 }}>
              <h3 style={{ margin: 0 }}>Repositories ({filteredRepos.length})</h3>
            </div>
            <input
              type="text"
              aria-label="Filter repositories"
              placeholder="Filter repositories…"
              value={repoSearch}
              onChange={(e) => setRepoSearch(e.target.value)}
              style={{ width: '100%' }}
            />
          </div>

          <div className="scroll-list">
            {loadingRepos ? (
              <div className="empty"><span className="spin" /> Loading repositories…</div>
            ) : filteredRepos.length === 0 ? (
              <div className="empty">No repositories found.</div>
            ) : (
              filteredRepos.map((repo) => (
                <div
                  key={repo.name}
                  role="button"
                  tabIndex={0}
                  className={`list-item ${selectedRepo?.name === repo.name ? 'active' : ''}`}
                  onClick={() => selectRepository(repo)}
                  onKeyDown={(e) => {
                    if (e.key === 'Enter' || e.key === ' ') {
                      e.preventDefault()
                      selectRepository(repo)
                    }
                  }}
                >
                  <div style={{ minWidth: 0 }}>
                    <div className="row" style={{ gap: 6 }}>
                      <Icon name="box" size={15} />
                      <b style={{ fontSize: 13.5, wordBreak: 'break-all' }}>{repo.name}</b>
                    </div>
                    <div className="row" style={{ gap: 4, marginTop: 4 }}>
                      {repo.canPull && <span className="badge info">pull</span>}
                      {repo.canPush && <span className="badge ok">push</span>}
                      {repo.canDelete && <span className="badge err">delete</span>}
                      <span
                        className="pull-count"
                        aria-label={`${repo.pullCount} pulls`}
                        title={`${repo.pullCount.toLocaleString()} pulls${repo.lastPulledAt ? `, last ${formatDate(repo.lastPulledAt)}` : ''}. ${PULL_COUNT_HINT}`}
                      >
                        <Icon name="download" size={12} /> {formatCount(repo.pullCount)}
                      </span>
                    </div>
                  </div>
                </div>
              ))
            )}
          </div>
        </div>

        {/* Column 2: Tags */}
        <div className="card tight">
          <div className="panel-head">
            <h3 style={{ margin: 0 }}>
              Tags {selectedRepo ? `(${tags.length})` : ''}
            </h3>
            <div className="muted" style={{ fontSize: 12, marginTop: 2 }}>
              {selectedRepo ? selectedRepo.name : 'Select a repository'}
            </div>
          </div>

          <div className="scroll-list">
            {!selectedRepo ? (
              <div className="empty">Select a repository to view its tags.</div>
            ) : loadingTags ? (
              <div className="empty"><span className="spin" /> Loading tags…</div>
            ) : !tags.length ? (
              <div className="empty">No tags in this repository.</div>
            ) : (
              tags.map((tag) => (
                <div
                  key={tag}
                  role="button"
                  tabIndex={0}
                  className={`list-item ${selectedRef === tag ? 'active' : ''}`}
                  onClick={() => selectTagOrDigest(tag)}
                  onKeyDown={(e) => {
                    if (e.key === 'Enter' || e.key === ' ') {
                      e.preventDefault()
                      selectTagOrDigest(tag)
                    }
                  }}
                >
                  <div className="row" style={{ gap: 6, minWidth: 0 }}>
                    <Icon name="tag" size={14} />
                    <span className="mono" style={{ fontWeight: 600 }}>{tag}</span>
                    {tagPulls[tag] && (
                      <span
                        className="pull-count"
                        aria-label={`${tagPulls[tag].pullCount} pulls`}
                        title={`${tagPulls[tag].pullCount.toLocaleString()} pulls, last ${formatDate(tagPulls[tag].lastPulledAt)}. ${PULL_COUNT_HINT}`}
                      >
                        <Icon name="download" size={12} /> {formatCount(tagPulls[tag].pullCount)}
                      </span>
                    )}
                  </div>
                  <div className="row" style={{ gap: 4 }} onClick={(e) => e.stopPropagation()}>
                    <button
                      className="ghost icon-btn sm"
                      aria-label={`Copy docker pull command for ${tag}`}
                      title={`Copy docker pull ${host}/${selectedRepo.name}:${tag}`}
                      onClick={() => copyText(`docker pull ${host}/${selectedRepo.name}:${tag}`, 'Pull command')}
                    >
                      <Icon name="copy" size={13} />
                    </button>
                    {tagsData.canDelete && (
                      <button
                        className="ghost danger icon-btn sm"
                        aria-label={`Delete tag ${tag}`}
                        title="Delete tag manifest"
                        onClick={() => handleDeleteManifest(tag)}
                      >
                        <Icon name="trash" size={13} />
                      </button>
                    )}
                  </div>
                </div>
              ))
            )}
          </div>
        </div>

        {/* Column 3: Manifest & Layer Inspector */}
        <div className="card">
          {!selectedRef ? (
            <div className="empty">
              <Icon name="layers" size={28} />
              <div>Select a tag to inspect its manifest, config blob, and filesystem layers.</div>
            </div>
          ) : loadingManifest ? (
            <div className="empty"><span className="spin" /> Inspecting manifest…</div>
          ) : !manifest ? (
            <div className="empty">Could not load manifest details.</div>
          ) : (
            <div style={{ display: 'flex', flexDirection: 'column', gap: 16 }}>
              <div className="row" style={{ justifyContent: 'space-between', alignItems: 'flex-start' }}>
                <div>
                  <div className="row" style={{ gap: 8 }}>
                    <h2 style={{ margin: 0 }}>{manifest.repository}:{manifest.reference}</h2>
                    <span className="badge accent">
                      {manifest.isMultiArch ? 'Multi-Arch Index' : `${manifest.os || 'linux'}/${manifest.architecture || 'amd64'}`}
                    </span>
                    <span className="badge">{formatBytes(manifest.totalSizeBytes)}</span>
                  </div>
                  <div className="row" style={{ gap: 8, marginTop: 6 }}>
                    <code style={{ fontSize: 11.5, wordBreak: 'break-all' }}>{manifest.digest || '—'}</code>
                    {manifest.digest && (
                      <button className="ghost sm" onClick={() => copyText(manifest.digest, 'Digest')}>
                        <Icon name="copy" size={12} /> Copy Digest
                      </button>
                    )}
                  </div>
                </div>

                {selectedRepo?.canDelete && (
                  <button className="danger sm" onClick={() => handleDeleteManifest(manifest.reference)}>
                    <Icon name="trash" size={14} />
                    Delete Manifest
                  </button>
                )}
              </div>

              {/* Pull Command Box */}
              <div className="code-bar">
                <code style={{ border: 0, background: 'none' }}>
                  docker pull {host}/{manifest.repository}:{manifest.reference}
                </code>
                <button className="ghost sm" onClick={() => copyText(`docker pull ${host}/${manifest.repository}:${manifest.reference}`, 'Pull command')}>
                  <Icon name="copy" size={13} /> Copy
                </button>
              </div>

              {/* Metadata Grid */}
              <div className="meta-grid">
                <div className="meta-card">
                  <div className="meta-label">Media Type</div>
                  <div className="mono" style={{ fontSize: 12, marginTop: 3, wordBreak: 'break-all' }}>{manifest.mediaType}</div>
                </div>
                <div className="meta-card">
                  <div className="meta-label">Created</div>
                  <div style={{ fontSize: 13, marginTop: 3 }}>{manifest.createdAt ? formatDate(manifest.createdAt) : 'Multi-arch / N/A'}</div>
                </div>
                {tags.includes(manifest.reference) && (
                  <div className="meta-card" title={PULL_COUNT_HINT}>
                    <div className="meta-label">Pulls of this tag</div>
                    <div style={{ fontSize: 13, marginTop: 3 }}>
                      {(tagPulls[manifest.reference]?.pullCount || 0).toLocaleString()}
                      {tagPulls[manifest.reference] && (
                        <span className="muted"> · last {formatDate(tagPulls[manifest.reference].lastPulledAt)}</span>
                      )}
                    </div>
                  </div>
                )}
                {manifest.layers?.length > 0 && (
                  <div className="meta-card">
                    <div className="meta-label">Layers</div>
                    <div style={{ fontSize: 13, marginTop: 3 }}>{manifest.layers.length} filesystem blobs ({formatBytes(manifest.totalSizeBytes)})</div>
                  </div>
                )}
              </div>

              {/* Multi-Arch Platforms Table */}
              {manifest.isMultiArch && manifest.platforms?.length > 0 && (
                <div>
                  <h3>Supported CPU Architectures ({manifest.platforms.length})</h3>
                  <div className="table-wrap" style={{ border: '1px solid var(--border)', borderRadius: 'var(--r-sm)' }}>
                    <table>
                      <thead>
                        <tr>
                          <th>Platform</th>
                          <th>Manifest Digest</th>
                          <th className="num">Manifest Size</th>
                          <th />
                        </tr>
                      </thead>
                      <tbody>
                        {manifest.platforms.map((p) => {
                          const isSelected = manifest.selectedPlatformDigest === p.digest
                          return (
                            <tr key={p.digest}>
                              <td>
                                <span className={`badge ${p.isAttestation ? '' : isSelected ? 'ok' : 'info'}`}>
                                  {p.os}/{p.architecture}{p.variant ? `/${p.variant}` : ''}
                                  {p.isAttestation ? ' (attestation)' : ''}
                                </span>
                              </td>
                              <td className="mono" style={{ fontSize: 12 }}>{p.digest}</td>
                              <td className="num muted">{formatBytes(p.size)}</td>
                              <td className="num">
                                <button
                                  className="sm"
                                  disabled={isSelected}
                                  onClick={() => selectTagOrDigest(manifest.reference, p.digest)}
                                >
                                  {isSelected ? 'Inspecting' : 'Inspect Platform'}
                                </button>
                              </td>
                            </tr>
                          )
                        })}
                      </tbody>
                    </table>
                  </div>
                </div>
              )}

              {/* Config Runtime Details */}
              {(manifest.entrypoint?.length > 0 || manifest.cmd?.length > 0 || manifest.exposedPorts?.length > 0) && (
                <div>
                  <h3>Container Config Blob Settings</h3>
                  <div style={{ display: 'grid', gridTemplateColumns: '120px 1fr', rowGap: 6, fontSize: 13, background: 'var(--bg2)', padding: 12, borderRadius: 'var(--r-sm)', border: '1px solid var(--border)' }}>
                    {manifest.entrypoint?.length > 0 && (
                      <>
                        <span className="muted">ENTRYPOINT:</span>
                        <code>{JSON.stringify(manifest.entrypoint)}</code>
                      </>
                    )}
                    {manifest.cmd?.length > 0 && (
                      <>
                        <span className="muted">CMD:</span>
                        <code>{JSON.stringify(manifest.cmd)}</code>
                      </>
                    )}
                    {manifest.exposedPorts?.length > 0 && (
                      <>
                        <span className="muted">EXPOSE:</span>
                        <div className="row" style={{ gap: 4 }}>
                          {manifest.exposedPorts.map((port) => (
                            <span key={port} className="badge purple">{port}</span>
                          ))}
                        </div>
                      </>
                    )}
                  </div>
                </div>
              )}

              {/* Layers Breakdown */}
              {manifest.layers?.length > 0 && (
                <div>
                  <h3>Filesystem Layer Blobs ({manifest.layers.length})</h3>
                  <div className="table-wrap" style={{ border: '1px solid var(--border)', borderRadius: 'var(--r-sm)' }}>
                    <table>
                      <thead>
                        <tr>
                          <th>#</th>
                          <th>Blob Digest (sha256)</th>
                          <th>Proportion</th>
                          <th className="num">Compressed Size</th>
                        </tr>
                      </thead>
                      <tbody>
                        {manifest.layers.map((layer, idx) => {
                          const pct = manifest.totalSizeBytes > 0
                            ? Math.max(2, Math.round((layer.size / manifest.totalSizeBytes) * 100))
                            : 0
                          return (
                            <tr key={`${layer.digest}-${idx}`}>
                              <td className="muted">{idx + 1}</td>
                              <td>
                                <code style={{ fontSize: 11.5 }}>{layer.digest}</code>
                              </td>
                              <td style={{ width: 140 }}>
                                <div className="bar">
                                  <i style={{ width: `${pct}%` }} />
                                </div>
                              </td>
                              <td className="num"><b>{formatBytes(layer.size)}</b></td>
                            </tr>
                          )
                        })}
                      </tbody>
                    </table>
                  </div>
                </div>
              )}
            </div>
          )}
        </div>
      </div>
      {confirmDialog}
    </div>
  )
}
