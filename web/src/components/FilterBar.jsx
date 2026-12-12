import Icon from './Icon'

/**
 * The search row above a list: choose what to search by, then type a value or pick one. The first field is chosen
 * from the start, so typing works at once; an empty value shows everything.
 *
 * `fields` lists the fields that can be searched: `{ value, label, placeholder }`, or with `options` and
 * `optionsPlaceholder` for a field whose value is picked from a list. `onChange(field, value)` reports edits;
 * switching the field clears the value. With `onSearch` the search runs when submitted (server-side lists);
 * without it, the page filters as the user types.
 */
export default function FilterBar({ fields, field, value, onChange, onSearch, onClear }) {
  const selected = fields.find((f) => f.value === field) ?? fields[0]

  return (
    <form
      className="filter-bar row"
      role="search"
      onSubmit={(e) => {
        e.preventDefault()
        onSearch?.()
      }}
    >
      <select
        className="filter-field"
        aria-label="Search by"
        value={selected.value}
        onChange={(e) => onChange(e.target.value, '')}
      >
        {fields.map((f) => (
          <option key={f.value} value={f.value}>{f.label}</option>
        ))}
      </select>

      {selected.options ? (
        <select
          className="filter-value"
          aria-label={selected.label}
          value={value}
          onChange={(e) => onChange(selected.value, e.target.value)}
        >
          <option value="">{selected.optionsPlaceholder}</option>
          {selected.options.map((o) => (
            <option key={o.value} value={o.value}>{o.label}</option>
          ))}
        </select>
      ) : (
        <input
          type="search"
          className="filter-value"
          aria-label={selected.label}
          placeholder={selected.placeholder || `${selected.label}…`}
          value={value}
          onChange={(e) => onChange(selected.value, e.target.value)}
        />
      )}

      {onSearch && (
        <button type="submit">
          <Icon name="search" size={14} /> Search
        </button>
      )}

      {value && (
        <button type="button" className="ghost" onClick={onClear}>
          Clear
        </button>
      )}
    </form>
  )
}
