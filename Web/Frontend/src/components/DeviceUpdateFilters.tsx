import { FilterOutlined } from '@ant-design/icons'
import { Button, Flex, Form, Input, Modal, Select } from 'antd'
import { useState } from 'react'
import type { DeviceUpdateHistoryQuery } from '../types/admin'

type SearchValues = Pick<DeviceUpdateHistoryQuery, 'machine' | 'componentType'>

export function DeviceUpdateFilters({ machine, componentType, placeholder, onSearch, onClear }: SearchValues & {
  placeholder: string
  onSearch: (values: SearchValues) => void
  onClear: () => void
}) {
  const [open, setOpen] = useState(false)
  const hasFilters = !!(machine || componentType)

  return (
    <>
      <Button icon={<FilterOutlined />} type={hasFilters ? 'primary' : 'default'} ghost={hasFilters}
        aria-haspopup="dialog" onClick={() => setOpen(true)}>筛选</Button>
      <Modal title="筛选" open={open} width={400} footer={null} destroyOnHidden onCancel={() => setOpen(false)}>
        <Form<SearchValues> key={JSON.stringify([machine, componentType])} layout="vertical" initialValues={{ machine, componentType }}
          onFinish={(values) => {
            setOpen(false)
            onSearch({ machine: (values.machine ?? '').trim(), componentType: values.componentType })
          }}>
          <Form.Item name="machine" label="设备">
            <Input allowClear placeholder={placeholder} />
          </Form.Item>
          <Form.Item name="componentType" label="组件">
            <Select allowClear options={[{ value: 'app', label: '主程序' }, { value: 'plugin', label: '插件' }]} placeholder="全部" />
          </Form.Item>
          <Flex gap={8} justify="end">
            {hasFilters && <Button onClick={() => {
              setOpen(false)
              onClear()
            }}>清除筛选</Button>}
            <Button type="primary" htmlType="submit">查询</Button>
          </Flex>
        </Form>
      </Modal>
    </>
  )
}
