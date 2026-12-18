import { SearchOutlined } from '@ant-design/icons'
import { Button, Flex, Input, Select } from 'antd'
import { useState } from 'react'
import type { DeviceUpdateHistoryQuery } from '../types/admin'

type SearchValues = Pick<DeviceUpdateHistoryQuery, 'machine' | 'componentType'>

type FilterProps = SearchValues & {
  placeholder: string
  hideComponent?: boolean
  onSearch: (values: SearchValues) => void
  onClear: () => void
}

export function DeviceUpdateFilters(props: FilterProps) {
  return <FilterForm key={JSON.stringify([props.machine, props.componentType])} {...props} />
}

function FilterForm({ machine, componentType, placeholder, hideComponent, onSearch, onClear }: FilterProps) {
  const [name, setName] = useState(machine)
  const [component, setComponent] = useState(componentType)
  return (
    <form role="search" aria-label="查询客户端记录" onSubmit={(event) => {
      event.preventDefault()
      onSearch({ machine: name.trim(), componentType: component })
    }}>
      <Flex gap={8} wrap align="center">
        <Input aria-label={placeholder} allowClear placeholder={placeholder} style={{ flex: '1 1 280px', maxWidth: 440 }}
          value={name} onChange={(event) => setName(event.target.value)} />
        {!hideComponent && <Select<'all' | 'app' | 'plugin'> aria-label="组件" value={component ?? 'all'} style={{ minWidth: 108 }}
          options={[{ value: 'all', label: '全部组件' }, { value: 'app', label: '主程序' }, { value: 'plugin', label: '插件' }]}
          onChange={(value) => setComponent(value === 'all' ? undefined : value)} />}
        <Button type="primary" htmlType="submit" icon={<SearchOutlined />}>查询</Button>
        <Button onClick={() => {
          setName('')
          setComponent(undefined)
          if (machine || componentType) onClear()
        }}>重置</Button>
      </Flex>
    </form>
  )
}
