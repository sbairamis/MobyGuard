import { useState } from 'react'
import { api, formatAge, formatBytes, formatCount, formatDate, PULL_COUNT_HINT, TAG_PULL_COUNT_HINT } from '../api'
import Access from '../components/Access'
import DeleteImageDialog from '../components/DeleteImageDialog'
import Icon from '../components/Icon'
import ImageDetails from '../components/ImageDetails'
import Modal from '../components/Modal'
import { useApiQuery } from '../hooks/useApiQuery'

export default function RegistryPage({ user, notify }) {
  const isAdmin = user?.userType === 'Admin'
  const host = window.location.host || 'registry.yourcompany.com'
  const notifyError = (err) => notify(err.message, 'err')

  const [repoSearch, setRepoSearch] = useState('')
  // Pins changed in this visit, shown at once while the server saves them.
  const [pinChanges, setPinChanges] = useState({})
  // What the user picked. Until they pick, the first repository is shown; a tag's details open when it is picked.
  const [selection, setSelection] = useState({ repo: null, ref: null, platform: null })
  const [tagFilter, setTagFilter] = useState('')
  const [tagSort, setTagSort] = useState('newest')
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
  const tagImages = Object.fromEntries((tagsData?.tagImages || []).map((t) => [t.tag, t]))
  // Tags that point to the same image, by its digest.
  const tagsByDigest = {}
  for (const image of tagsData?.tagImages || []) (tagsByDigest[image.digest] ??= []).push(image.tag)
  const tagQuery = tagFilter.trim().toLowerCase()
  const shownTags = tags
    .filter((t) => t.toLowerCase().includes(tagQuery))
    .sort(sortedByDate && tagSort === 'newest' ? () => 0 : (a, b) => a.localeCompare(b, undefined, { numeric: true }))
  // The pull command at the top: "latest" when there is one, otherwise the newest tag.
  const pullTag = tags.includes('latest') ? 'latest' : tags[0]

  const selectedRef = selection.repo === selectedRepo?.name ? selection.ref : null
  const platformDigest = selectedRef ? selection.platform : null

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
    setTagFilter('')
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
  }

  const openTag = (tag) => selectTagOrDigest(tag)
  const closeTag = () => setSelection({ repo: selectedRepo.name, ref: null, platform: null })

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
          {!selectedRepo ? (
            <div className="pane-body">
              <div className="empty">Pick a repository to see its tags.</div>
            </div>
          ) : (
            <>
              <div className="repo-head">
                <div className="repo-title">
                  <h2 className="image-ref" title={selectedRepo.name}>{selectedRepo.name}</h2>
                  <Access pull={selectedRepo.canPull} push={selectedRepo.canPush} delete={selectedRepo.canDelete} />
                </div>
                <p className="repo-meta">
                  {loadingTags ? 'Loading tags…' : `${tags.length} ${tags.length === 1 ? 'tag' : 'tags'}`}
                  <span aria-hidden="true"> · </span>
                  <span title={PULL_COUNT_HINT}>
                    {formatCount(selectedRepo.pullCount)} {selectedRepo.pullCount === 1 ? 'pull' : 'pulls'}
                    {selectedRepo.lastPulledAt && `, last ${formatAge(selectedRepo.lastPulledAt)}`}
                  </span>
                </p>
                {pullTag && (
                  <div className="code-bar">
                    <code>
                      <span className="prompt" aria-hidden="true">$</span>docker pull {host}/{selectedRepo.name}:{pullTag}
                    </code>
                    <button className="sm" onClick={() => copyText(`docker pull ${host}/${selectedRepo.name}:${pullTag}`, 'Pull command')}>
                      <Icon name="copy" size={13} /> Copy
                    </button>
                  </div>
                )}
                {tags.length > 0 && (
                  <div className="tag-tools">
                    <input
                      type="search"
                      aria-label="Filter tags"
                      placeholder="Filter tags"
                      value={tagFilter}
                      onChange={(e) => setTagFilter(e.target.value)}
                    />
                    <select aria-label="Sort tags" value={sortedByDate ? tagSort : 'name'} onChange={(e) => setTagSort(e.target.value)}>
                      {sortedByDate && <option value="newest">Newest first</option>}
                      <option value="name">By name</option>
                    </select>
                  </div>
                )}
              </div>

              <div className="pane-body">
                {loadingTags && !tags.length ? (
                  <div className="empty"><span className="spin" /> Loading tags…</div>
                ) : !tags.length ? (
                  <div className="empty">This repository has no tagged images.</div>
                ) : !shownTags.length ? (
                  <div className="empty">No tag contains “{tagFilter.trim()}”.</div>
                ) : (
                  <>
                    {!sortedByDate && (
                      <p className="list-note">
                        Listed by name: this repository has too many tags to read each image’s build date and size.
                      </p>
                    )}
                    <div className="table-wrap stackable compact tag-table">
                      <table>
                        <thead>
                          <tr>
                            <th>Tag</th>
                            <th>Built</th>
                            <th className="num">Size</th>
                            <th>Platforms</th>
                            <th className="num">Pulls</th>
                            <th><span className="visually-hidden">Actions</span></th>
                          </tr>
                        </thead>
                        <tbody>
                          {shownTags.map((tag) => {
                            const image = tagImages[tag]
                            const same = image ? (tagsByDigest[image.digest] || []).filter((t) => t !== tag) : []
                            const platforms = image?.platforms || []
                            return (
                              <tr key={tag} className={`clickable${selectedRef === tag ? ' selected' : ''}`} onClick={() => openTag(tag)}>
                                <td className="tag-cell">
                                  <button
                                    className="link-btn"
                                    title={`Show ${tag}`}
                                    onClick={(e) => {
                                      e.stopPropagation()
                                      openTag(tag)
                                    }}
                                  >
                                    {tag}
                                  </button>
                                  {same.length > 0 && (
                                    <div className="cell-sub" title={same.join(', ')}>
                                      Same image as {same.slice(0, 2).join(', ')}
                                      {same.length > 2 && ` and ${same.length - 2} more`}
                                    </div>
                                  )}
                                </td>
                                <td className="nowrap" data-label="Built">
                                  {tagDates[tag] ? (
                                    <time dateTime={tagDates[tag]} title={`Built ${formatDate(tagDates[tag])}`}>
                                      {formatAge(tagDates[tag])}
                                    </time>
                                  ) : (
                                    <span
                                      className="muted"
                                      title={image ? 'The image records no build time, or a fixed one such as 1 January 1970 from a reproducible build.' : undefined}
                                    >
                                      {image ? 'No build date' : '—'}
                                    </span>
                                  )}
                                </td>
                                <td className="num nowrap" data-label="Size">
                                  {image?.sizeBytes ? (
                                    <span title={platforms.length > 1 ? `Compressed size of ${platforms[0]}` : 'Compressed size'}>
                                      {formatBytes(image.sizeBytes)}
                                    </span>
                                  ) : (
                                    <span className="muted">—</span>
                                  )}
                                </td>
                                <td data-label="Platforms">
                                  {platforms.length > 1 ? (
                                    <span className="badge" title={platforms.join(', ')}>{platforms.length} platforms</span>
                                  ) : platforms.length === 1 ? (
                                    <span className="mono small">{platforms[0]}</span>
                                  ) : (
                                    <span className="muted">—</span>
                                  )}
                                </td>
                                <td className="num" data-label="Pulls">
                                  {tagPulls[tag] ? (
                                    <span
                                      title={`${tagPulls[tag].pullCount.toLocaleString()} pulls of this image, last ${formatDate(tagPulls[tag].lastPulledAt)}. ${TAG_PULL_COUNT_HINT}`}
                                    >
                                      {formatCount(tagPulls[tag].pullCount)}
                                    </span>
                                  ) : (
                                    <span className="muted">0</span>
                                  )}
                                </td>
                                <td className="num nowrap row-actions" onClick={(e) => e.stopPropagation()}>
                                  <button
                                    className="ghost icon-btn sm"
                                    aria-label={`Copy docker pull command for ${tag}`}
                                    title={`Copy docker pull ${host}/${selectedRepo.name}:${tag}`}
                                    onClick={() => copyText(`docker pull ${host}/${selectedRepo.name}:${tag}`, 'Pull command')}
                                  >
                                    <Icon name="copy" size={13} />
                                  </button>
                                  {tagsData?.canDelete && (
                                    <button
                                      className="ghost danger icon-btn sm"
                                      aria-label={`Delete tag ${tag}`}
                                      title={`Delete ${tag}`}
                                      onClick={() => handleDeleteManifest(tag)}
                                    >
                                      <Icon name="trash" size={13} />
                                    </button>
                                  )}
                                </td>
                              </tr>
                            )
                          })}
                        </tbody>
                      </table>
                    </div>
                  </>
                )}
              </div>
            </>
          )}
        </section>
      </div>

      {selectedRef && (
        <Modal
          title={
            <span className="image-ref">
              <span className="repo">{selectedRepo.name}:</span>
              {selectedRef}
            </span>
          }
          size="drawer"
          onClose={closeTag}
        >
          {loadingManifest && !manifest ? (
            <div className="empty"><span className="spin" /> Reading the image…</div>
          ) : !manifest ? (
            <div className="empty">
              <b>The image could not be read</b>
              <p>The registry did not return this tag. Refresh to load the repository again.</p>
            </div>
          ) : (
            <ImageDetails
              manifest={manifest}
              repository={selectedRepo}
              tags={tags}
              tagPulls={tagPulls}
              host={host}
              copyText={copyText}
              onShowPlatform={(digest) => selectTagOrDigest(selectedRef, digest)}
              onDelete={handleDeleteManifest}
            />
          )}
        </Modal>
      )}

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
