/**
 * A digest such as "sha256:6305…" with the hex in groups of four, so two digests can be compared at a glance.
 * The groups are separated by spacing, not characters: selecting and copying gives the exact digest.
 * `short` shows the first 12 hex characters, with the full digest in the tooltip.
 */
export default function Digest({ value, short = false }) {
  if (!value) return <span className="dim">—</span>
  const colon = value.indexOf(':')
  const algo = colon >= 0 ? value.slice(0, colon + 1) : ''
  const hex = colon >= 0 ? value.slice(colon + 1) : value
  const shown = short ? hex.slice(0, 12) : hex
  const groups = shown.match(/.{1,4}/g) || []

  return (
    <span className={`digest${short ? ' short' : ''}`} title={short ? value : undefined}>
      <span className="algo">{algo}</span>
      {groups.map((g, i) => (
        <span key={i} className="grp">{g}</span>
      ))}
      {short && hex.length > 12 && <span className="dim">…</span>}
    </span>
  )
}
