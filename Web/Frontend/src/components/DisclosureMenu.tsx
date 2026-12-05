import { useEffect, useId, useRef, useState, type ReactNode } from 'react'
import './DisclosureMenu.css'

export function DisclosureMenu({
  label,
  trigger,
  buttonClassName,
  className,
  panelClassName,
  disabled,
  children,
}: {
  label: string
  trigger: ReactNode
  buttonClassName?: string
  className?: string
  panelClassName?: string
  disabled?: boolean
  children: ReactNode
}) {
  const panelId = useId()
  const container = useRef<HTMLDivElement>(null)
  const button = useRef<HTMLButtonElement>(null)
  const [open, setOpen] = useState(false)

  useEffect(() => {
    if (!open) return
    function dismiss(event: PointerEvent) {
      if (!container.current?.contains(event.target as Node)) setOpen(false)
    }
    document.addEventListener('pointerdown', dismiss)
    return () => document.removeEventListener('pointerdown', dismiss)
  }, [open])

  function close() {
    button.current?.focus()
    setOpen(false)
  }

  return (
    <div
      ref={container}
      className={`disclosure-menu ${className ?? ''}`}
      onBlur={(event) => {
        if (!event.currentTarget.contains(event.relatedTarget)) setOpen(false)
      }}
      onKeyDown={(event) => {
        if (open && event.key === 'Escape') {
          event.preventDefault()
          close()
        }
      }}
    >
      <button
        ref={button}
        type="button"
        className={buttonClassName}
        aria-label={label}
        aria-expanded={open && !disabled}
        aria-controls={panelId}
        disabled={disabled}
        onClick={() => setOpen((current) => !current)}
      >
        {trigger}
      </button>
      <div
        id={panelId}
        className={`disclosure-menu-panel ${panelClassName ?? ''}`}
        hidden={!open || disabled}
        onClick={(event) => {
          if (event.target instanceof Element && event.target.closest('a[href]')) close()
        }}
      >
        {children}
      </div>
    </div>
  )
}
