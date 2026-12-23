import { formatAge, formatBytes, formatDate, TAG_PULL_COUNT_HINT } from '../api'
import Digest from './Digest'
import Icon from './Icon'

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

/**
 * Everything about one image: pull command, facts, platforms, how it starts and its layers. Shown in the side panel
 * a tag opens on the Images page. `tags` and `tagPulls` are the repository's, for the tag's pull count.
 */
export default function ImageDetails({ manifest, repository, tags, tagPulls, host, copyText, onShowPlatform, onDelete }) {
  const shownPulls = tagPulls[manifest.reference]
  // A multi-platform tag shows one platform's layers and size at a time; this names it, e.g. "linux/arm64/v8".
  const shownPlatformEntry = manifest.isMultiArch
    ? manifest.platforms?.find((p) => p.digest === manifest.selectedPlatformDigest)
    : null
  const shownPlatform = shownPlatformEntry
    ? [shownPlatformEntry.os, shownPlatformEntry.architecture, shownPlatformEntry.variant].filter(Boolean).join('/')
    : null

  return (
    <div className="inspector">
      <div className="inspector-title">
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
                          onClick={() => onShowPlatform(p.digest)}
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

      {repository.canDelete && (
        <div className="danger-zone">
          <p>Deleting removes this image from the registry, together with every tag that points to it.</p>
          <button className="danger sm" onClick={() => onDelete(manifest.reference)}>
            <Icon name="trash" size={14} />
            Delete image
          </button>
        </div>
      )}
    </div>
  )
}
