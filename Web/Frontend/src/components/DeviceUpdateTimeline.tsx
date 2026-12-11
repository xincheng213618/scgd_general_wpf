import { Collapse, Flex, Tag, Typography } from 'antd'
import type { DeviceInstalledUpdate, DeviceUpdateTimelineItem } from '../types/admin'
import { formatDeviceUpdateTime } from '../utils/updateDevices'
import { DeviceUpdateReleaseNotes } from './DeviceUpdateReleaseNotes'

type InstalledComponent = DeviceInstalledUpdate['components'][number]

function transition(from: string | null, to: string) {
  if (!from) return to
  return from === to ? `重新安装 ${to}` : `${from} → ${to}`
}

function UpdateSourceIp({ item }: { item: DeviceUpdateTimelineItem }) {
  return (
    <Typography.Text type="secondary">
      {item.kind === 'installed' ? '回执来源 IP' : '运行上报 IP'} {item.reportIp ?? '未记录'}
      {item.reportIp && item.reportLocation && ` · ${item.reportLocation}`}
    </Typography.Text>
  )
}

function InstalledComponents({ app, plugins }: { app?: InstalledComponent; plugins: InstalledComponent[] }) {
  return (
    <Flex vertical gap={12}>
      {app && <DeviceUpdateReleaseNotes fromVersion={app.fromVersion} toVersion={app.toVersion} />}
      {plugins.length > 0 && (
        <Collapse ghost size="small" items={plugins.map((plugin) => ({
          key: plugin.componentId,
          label: <Flex align="baseline" gap={8} wrap>
            <Typography.Text strong>{plugin.componentId}</Typography.Text>
            <Typography.Text>{transition(plugin.fromVersion, plugin.toVersion)}</Typography.Text>
          </Flex>,
          children: <DeviceUpdateReleaseNotes pluginId={plugin.componentId} fromVersion={plugin.fromVersion} toVersion={plugin.toVersion} />,
        }))} />
      )}
    </Flex>
  )
}

export function DeviceUpdateTimeline({ items }: { items: DeviceUpdateTimelineItem[] }) {
  const newestChange = items.findIndex((item) => item.kind === 'installed' || item.previousVersion !== null)

  return (
    <Flex vertical gap={12} style={{ maxWidth: 960, overflowWrap: 'anywhere' }}>
      <Typography.Text type="secondary">北京时间</Typography.Text>
      {items.map((item, index) => {
        if (item.kind === 'observed' && item.previousVersion === null) return (
          <Flex key={`observed-${item.id}`} align="baseline" gap={8} wrap>
            <Typography.Text type="secondary">最早已知运行版本</Typography.Text>
            <Typography.Text strong>{item.version}</Typography.Text>
            <Typography.Text type="secondary"><time dateTime={item.firstReportedAt}>{formatDeviceUpdateTime(item.firstReportedAt)}</time></Typography.Text>
            <UpdateSourceIp item={item} />
          </Flex>
        )

        const installed = item.kind === 'installed'
        const app = installed ? item.components.find((part) => part.componentType === 'app') : undefined
        const plugins = installed ? item.components.filter((part) => part.componentType === 'plugin') : []
        const time = installed ? item.completedAt : item.firstReportedAt
        const label = installed
          ? app ? `ColorVision ${transition(app.fromVersion, app.toVersion)}` : '插件更新'
          : `ColorVision ${transition(item.previousVersion, item.version)}`
        return (
          <Collapse key={installed ? item.operationId : `observed-${item.id}`} size="small"
            defaultActiveKey={index === newestChange ? 'details' : undefined}
            items={[{
              key: 'details',
              label: (
                <Flex align="baseline" justify="space-between" gap={8} wrap>
                  <Flex align="baseline" gap={8} wrap>
                    <Typography.Text strong>{label}</Typography.Text>
                    {plugins.length > 0 && <Typography.Text type="secondary">{plugins.length} 个插件</Typography.Text>}
                  </Flex>
                  <Flex align="baseline" gap={8} wrap>
                    <Tag color={installed ? 'green' : undefined} style={{ marginInlineEnd: 0 }}>{installed ? '安装完成' : '已上报运行'}</Tag>
                    <Typography.Text type="secondary"><time dateTime={time}>{formatDeviceUpdateTime(time)}</time></Typography.Text>
                    <UpdateSourceIp item={item} />
                  </Flex>
                </Flex>
              ),
              children: installed
                ? <InstalledComponents app={app} plugins={plugins} />
                : <DeviceUpdateReleaseNotes fromVersion={item.previousVersion} toVersion={item.version} />,
            }]}
          />
        )
      })}
    </Flex>
  )
}
