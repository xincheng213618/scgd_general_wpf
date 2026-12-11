import { useEffect, useRef, useState } from 'react'
import { publishRequestError } from '../utils/publishRequestError'

type PublishRequest<T> = (body: FormData, onProgress: (percent: number) => void) => Promise<T>

interface UploadState {
  active: boolean
  completed: number
  error: string
  percent: number
}

const initialState: UploadState = { active: false, completed: 0, error: '', percent: 0 }

export function usePublishUpload<T>(publish: PublishRequest<T>) {
  const [state, setState] = useState(initialState)
  const inFlight = useRef(false)
  const mounted = useRef(false)

  useEffect(() => {
    mounted.current = true
    return () => { mounted.current = false }
  }, [])

  async function submit(body: FormData) {
    if (inFlight.current) return null
    inFlight.current = true
    setState((current) => ({ ...current, active: true, error: '', percent: 0 }))
    try {
      const result = await publish(body, (percent) => {
        if (mounted.current) setState((current) => ({ ...current, percent }))
      })
      if (!mounted.current) return null
      setState((current) => ({ active: false, completed: current.completed + 1, error: '', percent: 100 }))
      return { result }
    } catch (error) {
      if (mounted.current) {
        setState((current) => ({ ...current, active: false, error: publishRequestError(error), percent: 0 }))
      }
      return null
    } finally {
      inFlight.current = false
    }
  }

  function clearFeedback() {
    if (!inFlight.current) setState((current) => ({ ...current, error: '', percent: 0 }))
  }

  return { ...state, submit, clearFeedback }
}
