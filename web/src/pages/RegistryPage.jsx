import { useState } from 'react'
import { api, formatAge, formatBytes, formatCount, formatDate, PULL_COUNT_HINT, TAG_PULL_COUNT_HINT } from '../api'
import Access from '../components/Access'
import DeleteImageDialog from '../components/DeleteImageDialog'
import Digest from '../components/Digest'
import Icon from '../components/Icon'
import { useApiQuery } from '../hooks/useApiQuery'

// Short names for the manifest formats a registry serves; the full media type stays in the label's tooltip.
const MEDIA_TYPE_NAMES = {
  'application/vnd.oci.image.index.v1+json': 'OCI index',
  'application/vnd.oci.image.manifest.v1+json': 'OCI manifest',
  'application/vnd.docker.distribution.manifest.list.v2+json': 'Docker manifest list',
  'application/vnd.docker.distribution.manifest.v2+json': 'Docker manifest'
}

// A build date, or null for none or the 1970/1980 placeholder of reproducible builds.
function buildDate(iso) {
  const date = iso ? new Date(iso) : null
  return date && !isNaN(date.getTime()) && date.getFullYear() > 1980 ? date : null
}

export default function RegistryPage({ user, notify }) {
  const isAdmin = user?.userType === 'Admin'
  const host = window.location.host || 'registry.yourcompany.com'
  const notifyError = (err) => notify(err.message, 'err')

  const [repoSearch, setRepoSearch] = useState('')
  // Pins changed in this visit, shown at once while the server saves them.
  const [pinChanges, setPinChanges] = useState({})
  // What the user picked. Until they pick, the first repository and its "latest" (or first) tag are shown.
  const [selection, setSelection] = useState({ repo: null, ref: null, platform: null })
  // Set by Refresh and after a delete: skip MobyGuard's short-lived cache of the catalog and of the tags.
  const [refreshCatalog, setRefreshCatalog] = useState(false)
  const [refreshTagsOf, setRefreshTagsOf] = useState(null)
  // The image being deleted, while its dialog is open. It keeps the repository it was opened for.
  const [deleteTarget, setDeleteTarget] = useState(null)

  // Every answer is matched to what was asked for: on a slow registry, an earlier repository's tags or an earlier
  // tag's manifest can arrive after the one clicked since, and must not show (or offer to delete the wrong
  // repository's tags) under the selected repository's name.
  const reposQuery = useApiQuery(`/api/v1/Registry/repositories${refreshCatalog ? '?refresh=true' : ''}`)
  const isPinned = (repo) => pinChanges[repo.name] ?? repo.isPinned
  // Pinned repositories first, each group in the server's order (by name).
  const loadedRepos = (reposQuery.data ?? reposQuery.previousData) || []
  const repos = [...loadedRepos.filter(isPinned), ...loadedRepos.filter((r) => !isPinned(r))]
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
  // Tags come newest build first. A repository with too many tags to read every build date is listed by name.
  const sortedByDate = tagsData?.sortedByDate ?? true
  const tagDates = Object.fromEntries((tagsData?.tagDates || []).map((t) => [t.tag, t.createdAt]))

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

  // On a phone the panes are stacked, and the one a pick fills can start near or below the bottom of the screen:
  // bring it up when it starts in the lower half.
  function reveal(paneLabel) {
    const pane = document.querySelector(`section.pane[aria-label="${paneLabel}"]`)
    if (!pane || !window.matchMedia('(max-width: 860px)').matches) return
    if (pane.getBoundingClientRect().top <= window.innerHeight / 2) return
    const reduceMotion = window.matchMedia('(prefers-reduced-motion: reduce)').matches
    pane.scrollIntoView({ behavior: reduceMotion ? 'auto' : 'smooth', block: 'start' })
  }

  function selectRepository(repo) {
    setRefreshTagsOf(null)
    setSelection({ repo: repo.name, ref: null, platform: null })
    reveal('Tags')
  }

  async function togglePin(repo) {
    const pin = !isPinned(repo)
    // Pinning reorders the list; the repository shown so far stays shown, even when it was only the first one.
    if (!selection.repo && selectedRepo) {
      setSelection((current) => ({ ...current, repo: selectedRepo.name }))
    }
    setPinChanges((changes) => ({ ...changes, [repo.name]: pin }))
    try {
      const path = `/api/v1/Registry/repositories/pins?repositoryName=${encodeURIComponent(repo.name)}`
      await (pin ? api.put(path) : api.del(path))
    } catch (err) {
      setPinChanges((changes) => ({ ...changes, [repo.name]: !pin }))
      notify(err.message, 'err')
    }
  }

  function selectTagOrDigest(reference, platform = null) {
    setSelection({ repo: selectedRepo.name, ref: reference, platform })
    if (!platform) reveal('Image details')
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
      notify('Garbage collection marked as done', 'ok')
    } catch (err) {
      notify(err.message, 'err')
    }
  }

  function handleDeleteManifest(reference) {
    if (!selectedRepo) return
    setDeleteTarget({ repository: selectedRepo.name, reference })
  }

  function handleImageDeleted() {
    setDeleteTarget(null)
    reloadSelectedRepository()
    gcQuery.reload()
  }

  async function copyText(text, label) {
    try {
      await navigator.clipboard.writeText(text)
      notify(`${label} copied`, 'ok')
    } catch {
      notify(`Could not copy ${label.toLowerCase()}`, 'err')
    }
  }

  const query = repoSearch.trim().toLowerCase()
  const filteredRepos = repos.filter((r) => r.name.toLowerCase().includes(query))
  const pendingGc = gcStatus?.pendingDeletedManifestsCount || 0
  const shownPulls = tagPulls[manifest?.reference]
  // A multi-platform tag shows one platform's layers and size at a time; this names it, e.g. "linux/arm64/v8".
  const shownPlatformEntry = manifest?.isMultiArch
    ? manifest.platforms?.find((p) => p.digest === manifest.selectedPlatformDigest)
    : null
  const shownPlatform = shownPlatformEntry
    ? [shownPlatformEntry.os, shownPlatformEntry.architecture, shownPlatformEntry.variant].filter(Boolean).join('/')
    : null

  return (
    <div className="page fill">
      <div className="page-head">
        <div>
          <h1>Images</h1>
        </div>
        <button onClick={refreshRegistry} disabled={loadingRepos}>
          <Icon name="refresh" size={15} />
          Refresh
        </button>
      </div>

      {repoError && (
        <div className="card alert-card warn" role="alert">
          <div className="row between">
            <div>
              <b>The registry could not be read</b>
              <p className="muted alert-text">{repoError}</p>
            </div>
            <button className="sm" onClick={refreshRegistry}>Try again</button>
          </div>
        </div>
      )}

      {isAdmin && pendingGc > 0 && (
        <div className="card alert-card info">
          <div className="row between top gap-12">
            <div className="grow">
              <b>
                {pendingGc} deleted {pendingGc === 1 ? 'image still uses' : 'images still use'} disk space
              </b>
              <p className="muted alert-text">
                The registry frees the space only when its garbage collection runs. Stop pushes first (stop the
                registry or make it read-only): blobs uploaded while it runs can be lost. Do not add{' '}
                <code>--delete-untagged</code>: it removes signatures and SBOMs, and on registry:2 also the platform
                images of every multi-platform tag.
              </p>
            </div>
            <div className="row">
              {(gcStatus.commands?.length ? gcStatus.commands : [{ registry: 'GC', command: gcStatus.recommendedCommand }]).map((c) => (
                <button
                  key={c.registry}
                  className="sm"
                  title={c.command}
                  onClick={() => copyText(c.command, `${c.registry} garbage collection command`)}
                >
                  <Icon name="copy" size={13} /> Copy {c.registry} command
                </button>
              ))}
              <button className="primary sm" onClick={handleAcknowledgeGc}>
                Mark as done
              </button>
            </div>
          </div>
        </div>
      )}

      <div className="explorer">
        <section className="pane" aria-label="Repositories">
          <div className="pane-head">
            <div className="pane-title">
              <h2>Repositories</h2>
              <span className="count">
                {query ? `${filteredRepos.length} of ${repos.length}` : repos.length}
              </span>
            </div>
            <input
              type="search"
              aria-label="Filter repositories"
              placeholder="Filter by name"
              value={repoSearch}
              onChange={(e) => setRepoSearch(e.target.value)}
              className="full-width"
            />
          </div>

          <div className="pane-body">
            {loadingRepos && !repos.length ? (
              <div className="empty"><span className="spin" /> Loading repositories…</div>
            ) : repoError && !repos.length ? (
              <div className="empty">
                <b>No repositories to show</b>
                <p>They appear here once the registry can be read.</p>
              </div>
            ) : !repos.length ? (
              <div className="empty">
                <b>No images yet</b>
                <p>
                  Push one with <code>docker push {host}/team/app:1.0</code> and it shows up here.
                </p>
              </div>
            ) : !filteredRepos.length ? (
              <div className="empty">No repository name contains “{repoSearch.trim()}”.</div>
            ) : (
              filteredRepos.map((repo) => (
                <div
                  key={repo.name}
                  role="button"
                  tabIndex={0}
                  aria-pressed={selectedRepo?.name === repo.name}
                  className={`list-item ${selectedRepo?.name === repo.name ? 'active' : ''}`}
                  onClick={() => selectRepository(repo)}
                  onKeyDown={(e) => {
                    if (e.target === e.currentTarget && (e.key === 'Enter' || e.key === ' ')) {
                      e.preventDefault()
                      selectRepository(repo)
                    }
                  }}
                >
                  <span className="item-name" title={repo.name}>{repo.name}</span>
                  <span
                    className="pull-count"
                    aria-label={`${repo.pullCount} pulls`}
                    title={`${repo.pullCount.toLocaleString()} pulls${repo.lastPulledAt ? `, last ${formatDate(repo.lastPulledAt)}` : ''}. ${PULL_COUNT_HINT}`}
                  >
                    <Icon name="download" size={12} /> {formatCount(repo.pullCount)}
                  </span>
                  <button
                    className={`ghost icon-btn sm pin-btn${isPinned(repo) ? ' pinned' : ''}`}
                    aria-label={`Pin ${repo.name}`}
                    aria-pressed={isPinned(repo)}
                    title={isPinned(repo) ? `Unpin ${repo.name}` : `Pin ${repo.name} to the top`}
                    onClick={(e) => {
                      e.stopPropagation()
                      togglePin(repo)
                    }}
                  >
                    <Icon name="pin" size={13} />
                  </button>
                </div>
              ))
            )}
          </div>
        </section>

        <section className="pane" aria-label="Tags">
          <div className="pane-head">
            <div className="pane-title">
              <h2>Tags</h2>
              {selectedRepo && !loadingTags && <span className="count">{tags.length}</span>}
            </div>
          </div>

          <div className="pane-body">
            {!selectedRepo ? (
              <div className="empty">Pick a repository to see its tags.</div>
            ) : loadingTags ? (
              <div className="empty"><span className="spin" /> Loading tags…</div>
            ) : !tags.length ? (
              <div className="empty">This repository has no tagged images.</div>
            ) : (
              <>
                {!sortedByDate && (
                  <p className="list-note">Listed by name: this repository has too many tags to sort them by build date.</p>
                )}
                {tags.map((tag) => (
                  <div
                    key={tag}
                    role="button"
                    tabIndex={0}
                    aria-pressed={selectedRef === tag}
                    className={`list-item ${selectedRef === tag ? 'active' : ''}`}
                    onClick={() => selectTagOrDigest(tag)}
                    onKeyDown={(e) => {
                      if (e.target === e.currentTarget && (e.key === 'Enter' || e.key === ' ')) {
                        e.preventDefault()
                        selectTagOrDigest(tag)
                      }
                    }}
                  >
                    <div className="tag-text shrink">
                      <span className="item-name" title={tag}>{tag}</span>
                      {(sortedByDate || tagPulls[tag]) && (
                        <span className="tag-meta">
                          {sortedByDate &&
                            (tagDates[tag] ? (
                              <time dateTime={tagDates[tag]} title={`Built ${formatDate(tagDates[tag])}`}>
                                {formatAge(tagDates[tag])}
                              </time>
                            ) : (
                              <span title="The image records no build time, or a fixed one such as 1 January 1970 from a reproducible build.">
                                No build date
                              </span>
                            ))}
                          {tagPulls[tag] && (
                            <span
                              className="pull-count"
                              aria-label={`${tagPulls[tag].pullCount} pulls`}
                              title={`${tagPulls[tag].pullCount.toLocaleString()} pulls of this image, last ${formatDate(tagPulls[tag].lastPulledAt)}. ${TAG_PULL_COUNT_HINT}`}
                            >
                              <Icon name="download" size={12} /> {formatCount(tagPulls[tag].pullCount)}
                            </span>
                          )}
                        </span>
                      )}
                    </div>
                    <div className="item-actions" onClick={(e) => e.stopPropagation()}>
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
                          title={`Delete ${tag}`}
                          onClick={() => handleDeleteManifest(tag)}
                        >
                          <Icon name="trash" size={13} />
                        </button>
                      )}
                    </div>
                  </div>
                ))}
              </>
            )}
          </div>
        </section>

        <section className="pane" aria-label="Image details">
          <div className="pane-body inspect">
            {!selectedRef ? (
              <div className="empty">
                <Icon name="layers" size={26} />
                <p>Pick a tag to see its pull command, digest and layers.</p>
              </div>
            ) : loadingManifest ? (
              <div className="empty"><span className="spin" /> Reading the image…</div>
            ) : !manifest ? (
              <div className="empty">
                <b>The image could not be read</b>
                <p>The registry did not return this tag. Refresh to load the repository again.</p>
              </div>
            ) : (
              <div className="inspector">
                <div className="inspector-title">
                  <h2 className="image-ref">
                    <span className="repo">{manifest.repository}:</span>{manifest.reference}
                  </h2>
                  <div className="row gap-6">
                    <span className="badge">
                      {manifest.isMultiArch
                        ? `${manifest.platforms?.filter((p) => !p.isAttestation).length || 0} platforms`
                        : `${manifest.os || 'linux'}/${manifest.architecture || 'amd64'}`}
                    </span>
                    {manifest.mediaType && (
                      <span className="badge" title={manifest.mediaType}>
                        {MEDIA_TYPE_NAMES[manifest.mediaType] ?? manifest.mediaType}
                      </span>
                    )}
                  </div>
                </div>

                <div className="code-bar">
                  <code>
                    <span className="prompt" aria-hidden="true">$</span>docker pull {host}/{manifest.repository}:{manifest.reference}
                  </code>
                  <button className="sm" onClick={() => copyText(`docker pull ${host}/${manifest.repository}:${manifest.reference}`, 'Pull command')}>
                    <Icon name="copy" size={13} /> Copy
                  </button>
                </div>

                <dl className="facts framed">
                  <div>
                    <dt>Created</dt>
                    <dd>
                      {buildDate(manifest.createdAt) ? (
                        <>
                          <time dateTime={manifest.createdAt} title={formatDate(manifest.createdAt)}>
                            {buildDate(manifest.createdAt).toLocaleDateString(undefined, { dateStyle: 'medium' })}
                          </time>
                          <div className="muted small">{formatAge(manifest.createdAt)}</div>
                        </>
                      ) : (
                        'Not recorded'
                      )}
                    </dd>
                  </div>
                  {tags.includes(manifest.reference) && (
                    <div title={TAG_PULL_COUNT_HINT}>
                      <dt>Pulls of this image</dt>
                      <dd>
                        {(shownPulls?.pullCount || 0).toLocaleString()}
                        {shownPulls?.lastPulledAt && (
                          <div className="muted small">
                            <time dateTime={shownPulls.lastPulledAt} title={formatDate(shownPulls.lastPulledAt)}>
                              last {formatAge(shownPulls.lastPulledAt)}
                            </time>
                          </div>
                        )}
                      </dd>
                    </div>
                  )}
                  {manifest.layers?.length > 0 && (
                    <div>
                      <dt>Size</dt>
                      <dd>
                        {formatBytes(manifest.totalSizeBytes)}
                        <div className="muted small">
                          {manifest.layers.length} {manifest.layers.length === 1 ? 'layer' : 'layers'}
                          {shownPlatform && `, ${shownPlatform}`}
                        </div>
                      </dd>
                    </div>
                  )}
                  {selectedRepo && (
                    <div>
                      <dt>Your access</dt>
                      <dd>
                        <Access pull={selectedRepo.canPull} push={selectedRepo.canPush} delete={selectedRepo.canDelete} />
                      </dd>
                    </div>
                  )}
                  <div className="wide">
                    <dt>Digest</dt>
                    <dd className="digest-row">
                      <Digest value={manifest.digest} />
                      {manifest.digest && (
                        <button className="ghost icon-btn sm" aria-label="Copy digest" title="Copy digest" onClick={() => copyText(manifest.digest, 'Digest')}>
                          <Icon name="copy" size={13} />
                        </button>
                      )}
                    </dd>
                  </div>
                </dl>

                {manifest.isMultiArch && manifest.platforms?.length > 0 && (
                  <div>
                    <h3 className="section-title">Platforms</h3>
                    <div className="table-wrap bordered">
                      <table>
                        <thead>
                          <tr>
                            <th>Platform</th>
                            <th>Digest</th>
                            <th><span className="visually-hidden">Show</span></th>
                          </tr>
                        </thead>
                        <tbody>
                          {manifest.platforms.map((p) => {
                            const isSelected = manifest.selectedPlatformDigest === p.digest
                            return (
                              <tr key={p.digest} className={isSelected ? 'selected' : ''}>
                                <td className="nowrap">
                                  <span className="mono">
                                    {p.os}/{p.architecture}{p.variant ? `/${p.variant}` : ''}
                                  </span>
                                  {p.isAttestation && <span className="muted"> (attestation)</span>}
                                </td>
                                <td><Digest value={p.digest} short /></td>
                                <td className="num">
                                  <button
                                    className="sm"
                                    disabled={isSelected}
                                    onClick={() => selectTagOrDigest(manifest.reference, p.digest)}
                                  >
                                    {isSelected ? 'Shown' : 'Show'}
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

                {(manifest.entrypoint?.length > 0 || manifest.cmd?.length > 0 || manifest.exposedPorts?.length > 0) && (
                  <div>
                    <h3 className="section-title">How it starts</h3>
                    <div className="config-grid">
                      {manifest.entrypoint?.length > 0 && (
                        <>
                          <span>ENTRYPOINT</span>
                          <code>{JSON.stringify(manifest.entrypoint)}</code>
                        </>
                      )}
                      {manifest.cmd?.length > 0 && (
                        <>
                          <span>CMD</span>
                          <code>{JSON.stringify(manifest.cmd)}</code>
                        </>
                      )}
                      {manifest.exposedPorts?.length > 0 && (
                        <>
                          <span>EXPOSE</span>
                          <div className="row gap-4">
                            {manifest.exposedPorts.map((port) => (
                              <code key={port}>{port}</code>
                            ))}
                          </div>
                        </>
                      )}
                    </div>
                  </div>
                )}

                {manifest.layers?.length > 0 && (
                  <div>
                    <h3 className="section-title">{shownPlatform ? `Layers of ${shownPlatform}` : 'Layers'}</h3>
                    <div className="table-wrap bordered">
                      <table>
                        <thead>
                          <tr>
                            <th className="num">#</th>
                            <th>Digest</th>
                            <th>Share of the image</th>
                            <th className="num">Size</th>
                          </tr>
                        </thead>
                        <tbody>
                          {manifest.layers.map((layer, idx) => {
                            const pct = manifest.totalSizeBytes > 0
                              ? Math.max(2, Math.round((layer.size / manifest.totalSizeBytes) * 100))
                              : 0
                            return (
                              <tr key={`${layer.digest}-${idx}`}>
                                <td className="num muted">{idx + 1}</td>
                                <td><Digest value={layer.digest} short /></td>
                                <td className="bar-cell">
                                  <div className="bar" role="img" aria-label={`${pct}% of the image`}>
                                    <i style={{ width: `${pct}%` }} />
                                  </div>
                                </td>
                                <td className="num">{formatBytes(layer.size)}</td>
                              </tr>
                            )
                          })}
                        </tbody>
                      </table>
                    </div>
                  </div>
                )}

                {selectedRepo?.canDelete && (
                  <div className="danger-zone">
                    <p>Deleting removes this image from the registry, together with every tag that points to it.</p>
                    <button className="danger sm" onClick={() => handleDeleteManifest(manifest.reference)}>
                      <Icon name="trash" size={14} />
                      Delete image
                    </button>
                  </div>
                )}
              </div>
            )}
          </div>
        </section>
      </div>
      {deleteTarget && (
        <DeleteImageDialog
          repository={deleteTarget.repository}
          reference={deleteTarget.reference}
          notify={notify}
          onClose={() => setDeleteTarget(null)}
          onDeleted={handleImageDeleted}
        />
      )}
    </div>
  )
}
