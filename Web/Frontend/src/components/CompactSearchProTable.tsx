import { FilterOutlined } from '@ant-design/icons'
import { ProTable, type ParamsType, type ProTableProps } from '@ant-design/pro-components'
import { Button, Space } from 'antd'
import { useEffect, useId, useRef, useState } from 'react'

export function CompactSearchProTable<DataType extends ParamsType, Params extends ParamsType = ParamsType, ValueType = 'text'>(
  props: ProTableProps<DataType, Params, ValueType>,
) {
  const [open, setOpen] = useState(false)
  const panelId = useId()
  const panel = useRef<HTMLDivElement>(null)

  useEffect(() => {
    if (open) panel.current?.focus()
  }, [open])

  if (props.search === false || props.type === 'form' || props.toolBarRender === false) {
    return <ProTable<DataType, Params, ValueType> {...props} />
  }

  return (
    <ProTable<DataType, Params, ValueType> {...props}
      search={{ collapsed: false, collapseRender: false, ...props.search }}
      headerTitle={(
        <Space wrap size={8}>
          {props.headerTitle}
          <Button size="small" icon={<FilterOutlined />} aria-expanded={open} aria-controls={panelId}
            onClick={() => setOpen((previous) => !previous)}>筛选</Button>
        </Space>
      )}
      searchFormRender={(tableProps, defaultForm) => (
        <div id={panelId} ref={panel} hidden={!open} tabIndex={-1} role="region" aria-label="筛选条件">
          {props.searchFormRender ? props.searchFormRender(tableProps, defaultForm) : defaultForm}
        </div>
      )} />
  )
}
