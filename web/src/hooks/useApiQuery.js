import { useCallback, useEffect, useEffectEvent, useState } from 'react'
import { api } from '../api'

/**
 * Loads `path` with a GET request whenever it changes, and on `reload()`. Pass null to load nothing.
 *
 * Only the latest request may set the result. When a slow answer for an earlier path (an earlier page, filter or
 * repository) arrives after a newer request was made, it is dropped, so a page never shows data for something
 * other than what is selected.
 *
 * - `data`: the answer to the current request; undefined while it loads or when it failed.
 * - `previousData`: the last answer received for any request, kept while a new one loads or after a failure, so a
 *   table keeps its rows and counts instead of flickering.
 */
export function useApiQuery(path, { onError } = {}) {
  const [version, setVersion] = useState(0)
  const [result, setResult] = useState({ key: null, data: undefined, error: null, previousData: undefined })
  const key = path ? `${version} ${path}` : null
  const reportError = useEffectEvent((error) => onError?.(error))

  useEffect(() => {
    if (!key) return undefined
    let current = true
    api.get(path).then(
      (data) => {
        if (current) setResult({ key, data, error: null, previousData: data })
      },
      (error) => {
        if (!current) return
        setResult((prev) => ({ key, data: undefined, error, previousData: prev.previousData }))
        reportError(error)
      }
    )
    return () => {
      current = false
    }
  }, [key, path])

  const reload = useCallback(() => setVersion((v) => v + 1), [])
  const settled = key !== null && result.key === key

  return {
    data: settled ? result.data : undefined,
    previousData: result.previousData,
    error: settled ? result.error : null,
    loading: key !== null && !settled,
    reload
  }
}
