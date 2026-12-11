import {
  ArrowDownOutlined,
  ArrowUpOutlined,
  ColumnHeightOutlined,
  FullscreenExitOutlined,
  FullscreenOutlined,
  SettingOutlined,
} from '@ant-design/icons'
import {
  Alert,
  Button,
  Card,
  Checkbox,
  ConfigProvider,
  Drawer,
  Dropdown,
  Empty,
  Flex,
  Select,
  Space,
  Table,
  Tooltip,
  Typography,
  theme,
  type TableColumnType,
  type TableProps,
} from 'antd'
import { useEffect, useRef, useState, type ReactNode } from 'react'

type Pin = 'left' | 'none' | 'right'

export type ConfigurableColumn<T> = Omit<TableColumnType<T>, 'key' | 'title' | 'fixed' | 'hidden'> & {
  key: string
  title: string
  fixed?: Exclude<Pin, 'none'>
}

interface ConfigurableTableProps<T extends object> extends Pick<TableProps<T>, 'dataSource' | 'loading' | 'rowKey' | 'scroll'> {
  title: string
  columns: ConfigurableColumn<T>[]
  actions?: ReactNode
  children?: ReactNode
  pagination?: TableProps<T>['pagination']
}

const densities = [
  { key: 'large', label: '宽松' },
  { key: 'middle', label: '中等' },
  { key: 'small', label: '紧凑' },
] as const

const pinOptions = [
  { value: 'left', label: '固定在列首' },
  { value: 'none', label: '不固定' },
  { value: 'right', label: '固定在列尾' },
]
const pinOrder: Record<Pin, number> = { left: 0, none: 1, right: 2 }

export function ConfigurableTable<T extends object>({
  title, columns, actions, children, pagination = false, ...tableProps
}: ConfigurableTableProps<T>) {
  const { token } = theme.useToken()
  const region = useRef<HTMLElement>(null)
  const [fullscreen, setFullscreen] = useState(false)
  const [fullscreenError, setFullscreenError] = useState('')
  const [density, setDensity] = useState<(typeof densities)[number]['key']>('middle')
  const [settingsOpen, setSettingsOpen] = useState(false)
  const [order, setOrder] = useState<string[]>([])
  const [hidden, setHidden] = useState<string[]>([])
  const [pins, setPins] = useState<Record<string, Pin>>({})

  useEffect(() => {
    const syncFullscreen = () => setFullscreen(document.fullscreenElement === region.current)
    document.addEventListener('fullscreenchange', syncFullscreen)
    return () => document.removeEventListener('fullscreenchange', syncFullscreen)
  }, [])

  const toggleFullscreen = async () => {
    const element = region.current
    if (!element) return
    setFullscreenError('')
    try {
      if (document.fullscreenElement === element) await document.exitFullscreen()
      else await element.requestFullscreen()
    } catch {
      setFullscreenError('浏览器未能切换表格全屏状态。')
    }
  }

  const orderByKey = new Map(order.map((key, index) => [key, index]))
  const ordered = columns.map((column, index) => ({
    column,
    order: orderByKey.get(column.key) ?? order.length + index,
    pin: pins[column.key] ?? column.fixed ?? 'none',
    visible: !hidden.includes(column.key),
  })).sort((a, b) => pinOrder[a.pin] - pinOrder[b.pin] || a.order - b.order)
  const shown = ordered.flatMap(({ column, pin, visible }) =>
    visible ? [{ ...column, fixed: pin === 'none' ? undefined : pin }] : [])

  const moveColumn = (index: number, offset: -1 | 1) => {
    const targetIndex = index + offset
    const keys = ordered.map(({ column }) => column.key)
    const [key] = keys.splice(index, 1)
    keys.splice(targetIndex, 0, key)
    setOrder(keys)
  }

  const resetColumns = () => {
    setOrder([])
    setHidden([])
    setPins({})
  }

  const getTableContainer = () => region.current ?? document.body
  const fullscreenLabel = fullscreen ? '退出全屏' : '全屏'

  return (
    <section
      ref={region}
      aria-label={title}
      style={fullscreen ? { overflow: 'auto', background: token.colorBgLayout, padding: token.padding } : { minWidth: 0 }}
    >
      <ConfigProvider getPopupContainer={getTableContainer}>
        <Card styles={{ body: { padding: 0 } }}>
          <Flex align="center" justify="space-between" gap={8} wrap style={{ padding: token.padding }}>
            <Typography.Title level={2} style={{ margin: 0, fontSize: token.fontSizeLG }}>{title}</Typography.Title>
            <Flex align="center" gap={8} wrap>
              {actions}
              <Space.Compact aria-label="表格视图" role="group">
                <Dropdown autoFocus trigger={['click']} menu={{
                  items: densities.map(({ key, label }) => ({ key, label })),
                  selectable: true,
                  selectedKeys: [density],
                  onClick: ({ key }) => {
                    const item = densities.find((choice) => choice.key === key)
                    if (item) setDensity(item.key)
                  },
                }}>
                  <Button aria-label="表格密度" title="表格密度" aria-haspopup="menu" icon={<ColumnHeightOutlined />} />
                </Dropdown>
                <Button
                  aria-label={fullscreenLabel}
                  title={fullscreenLabel}
                  icon={fullscreen ? <FullscreenExitOutlined /> : <FullscreenOutlined />}
                  disabled={!document.fullscreenEnabled}
                  onClick={toggleFullscreen}
                />
                <Button
                  aria-label="列设置"
                  title="列设置"
                  aria-haspopup="dialog"
                  icon={<SettingOutlined />}
                  onClick={() => setSettingsOpen(true)}
                />
              </Space.Compact>
            </Flex>
          </Flex>
          {fullscreenError && <Alert showIcon type="error" message={fullscreenError} style={{ margin: token.marginSM }} />}
          {shown.length > 0 ? (
            <Table {...tableProps} columns={shown} size={density} pagination={pagination} />
          ) : (
            <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description="请在列设置中选择要显示的列" />
          )}
        </Card>
        <Drawer
          title="列设置"
          open={settingsOpen}
          onClose={() => setSettingsOpen(false)}
          getContainer={getTableContainer}
          width="min(100%, 420px)"
          extra={<Button size="small" onClick={resetColumns}>重置</Button>}
        >
          <Flex vertical gap={12}>
            <Checkbox
              checked={shown.length === columns.length}
              indeterminate={shown.length > 0 && shown.length < columns.length}
              onChange={(event) => setHidden(event.target.checked ? [] : columns.map((column) => column.key))}
            >
              显示全部列
            </Checkbox>
            {ordered.map(({ column, pin, visible }, index) => (
              <Flex key={column.key} align="center" justify="space-between" gap={8} wrap>
                <Checkbox
                  checked={visible}
                  onChange={(event) => setHidden((previous) => event.target.checked
                    ? previous.filter((key) => key !== column.key) : [...previous, column.key])}
                >
                  {column.title}
                </Checkbox>
                <Space size={4}>
                  <Select
                    size="small"
                    aria-label={`${column.title}列固定位置`}
                    options={pinOptions}
                    value={pin}
                    onChange={(value: Pin) => setPins((previous) => ({ ...previous, [column.key]: value }))}
                  />
                  <Tooltip title="上移">
                    <Button
                      size="small"
                      aria-label={`上移${column.title}列`}
                      icon={<ArrowUpOutlined />}
                      disabled={ordered[index - 1]?.pin !== pin}
                      onClick={() => moveColumn(index, -1)}
                    />
                  </Tooltip>
                  <Tooltip title="下移">
                    <Button
                      size="small"
                      aria-label={`下移${column.title}列`}
                      icon={<ArrowDownOutlined />}
                      disabled={ordered[index + 1]?.pin !== pin}
                      onClick={() => moveColumn(index, 1)}
                    />
                  </Tooltip>
                </Space>
              </Flex>
            ))}
          </Flex>
        </Drawer>
        {children}
      </ConfigProvider>
    </section>
  )
}
