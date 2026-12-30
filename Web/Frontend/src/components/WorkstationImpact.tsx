import { Alert, AutoComplete, Button, Card, Empty, Flex, Form, Input, Pagination, Segmented, Spin, Tag, Typography } from 'antd'
import { useCallback, useState } from 'react'
import { Link } from 'react-router-dom'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { usePhoneLayout } from '../hooks/usePhoneLayout'
import { getPreviewCatalog, getReleaseImpact } from '../services/workstations'
import type { ComponentPreview, PreviewQuery, StationImpact } from '../types/workstations'
import { formatDeviceUpdateTime as time } from '../utils/updateDevices'
import {
  batchWarning, decisionLabels, decisionSummary, impactPath, impactSearch, packageWarning,
  historicalReport, previewSummary, recordedWarning, stationLink, stationTitle,
} from '../utils/workstations'
import { DeviceUpdateReleaseNotes } from './DeviceUpdateReleaseNotes'
import { ResourceError, ResourceRefresh } from './ResourceRefresh'

const packageSource = { planned: '拟发布', current: '当前包', archive: '历史包' }
const hostStatus = { same: '主程序不变', upgrade: '主程序升级', downgrade: '主程序降版', unknown: '主程序待核实' }

function ReleaseNotes({ fromVersion, toVersion, pluginId }: { fromVersion: string; toVersion: string; pluginId?: string }) {
  const [open, setOpen] = useState(false)
  if (fromVersion === toVersion) return null
  return (
    <div>
      <Button size="small" type="link" style={{ padding: 0 }} onClick={() => setOpen(!open)}
        aria-expanded={open}>{open ? '收起说明' : '查看变更说明'}</Button>
      {open && <DeviceUpdateReleaseNotes pluginId={pluginId} fromVersion={fromVersion} toVersion={toVersion} />}
    </div>
  )
}

function ComponentResult({ value }: { value: ComponentPreview }) {
  const { candidate, alternative, version, id } = value
  const warning = recordedWarning(value)
  const problem = packageWarning(value)
  const batch = batchWarning(value)
  const good = value.status === 'upgrade' && !candidate?.hashPending
  const color = good ? 'green' : value.status === 'same' ? 'default' : 'gold'
  return (
    <Flex vertical gap={5} className="station-line">
      <Flex gap={8} align="center" wrap>
        <Typography.Text strong>{value.kind === 'project' ? '项目包 ' : value.kind ? '插件 ' : ''}{id}</Typography.Text>
        <span>{version} → {candidate?.version ?? '—'}</span>
        <Tag color={color}>{value.kind ? decisionSummary(value) : decisionSummary(value).replace('验收版', '起始版')}</Tag>
        {candidate && !problem && <Typography.Text type="secondary">
          {packageSource[candidate.source]} · {candidate.requiresVersion ? `主程序 ≥ ${candidate.requiresVersion}` : '未设最低版本'}
        </Typography.Text>}
      </Flex>
      {problem && <Typography.Text type="warning">{problem}</Typography.Text>}
      {batch && <Typography.Text type="warning">{batch}</Typography.Text>}
      {warning && <Typography.Text type="secondary">{value.kind ? warning : warning.replace('验收包', '起始包')}</Typography.Text>}
      {value.marker && <Typography.Text type="warning">发布指针 {value.marker.version} 缺少对应包。{!batch && '桌面端可能回退到该指针，'}需先核实制品。</Typography.Text>}
      {candidate && candidate.source !== 'planned' && <ReleaseNotes fromVersion={version} toVersion={candidate.version} pluginId={id} />}
      {alternative && <>
        <Typography.Text>{batch || problem ? '另有更高兼容版供比对' : '可选的更高兼容版本'} {alternative.version}（{packageSource[alternative.source]}，
          {alternative.requiresVersion ? `主程序 ≥ ${alternative.requiresVersion}` : '未设最低版本'}
          {alternative.hashPending ? '，包校验信息待补' : ''}）</Typography.Text>
        <ReleaseNotes fromVersion={version} toVersion={alternative.version} pluginId={id} />
      </>}
      {value.choices && <details className="station-history-entry">
        <summary>查看当前包与历史包（{value.choices.length}{value.moreChoices ? '+' : ''}）</summary>
        <Flex vertical gap={6}>
          {value.choices.map((option, index) => <Flex key={index} gap={8} wrap align="center">
            <strong>{option.version}</strong>
            <span>{packageSource[option.source]}</span>
            {!option.problem && <span>{option.requiresVersion ? `主程序 ≥ ${option.requiresVersion}` : '未设最低版本'}</span>}
            <Tag color={option.status === 'upgrade' && !option.hashPending ? 'green' : 'default'}>
              {option.status === 'downgrade' ? '低于起始版本' : decisionLabels[option.status]}
              {option.hashPending && ' · 包校验信息待补'}
            </Tag>
          </Flex>)}
          {value.moreChoices && <Typography.Text type="secondary">已列出最新 100 个包，需要核对更早版本时请直接输入版本号。</Typography.Text>}
        </Flex>
      </details>}
    </Flex>
  )
}

function StationResult({ value }: { value: StationImpact }) {
  const { id, acceptedOn, baselineVersion, hostVersion, reportedVersion, components } = value
  return (
    <article className="impact-result">
      <Flex wrap align="center" justify="space-between" gap={8}>
        <Link to={stationLink(id)}><strong>{stationTitle(value)}</strong></Link>
        <Typography.Text type="secondary">{acceptedOn ? `${acceptedOn} 验收` : '尚未登记验收'}</Typography.Text>
      </Flex>
      {baselineVersion && hostVersion ? <>
        <Flex align="center" wrap gap={9}>
          <span>主程序 {baselineVersion} → {hostVersion}</span>
          <Tag color={value.hostChange === 'downgrade' ? 'gold' : 'blue'}>{hostStatus[value.hostChange]}</Tag>
          {reportedVersion && value.reportedPeriod !== 'after'
            ? <Typography.Text type="secondary">{historicalReport(value.reportedPeriod)} · {reportedVersion} · {time(value.reportedAt)}</Typography.Text>
            : reportedVersion && reportedVersion !== baselineVersion &&
              <Typography.Text type="warning">{time(value.reportedAt)} 上报 {reportedVersion}，与验收版不同</Typography.Text>}
        </Flex>
        <ReleaseNotes fromVersion={baselineVersion} toVersion={hostVersion} />
        {components.length === 0 && <Typography.Text type="secondary">验收时未登记组件，无法预演项目包与插件。</Typography.Text>}
        {components.map((entry) => <ComponentResult key={entry.id} value={entry} />)}
      </> : <Typography.Text type="secondary">没有验收清单，无法推断已装版本。请打开档案登记。</Typography.Text>}
    </article>
  )
}

function ImpactFilters({ id, onApply }: { id: string; onApply: (query: PreviewQuery) => void }) {
  const [form] = Form.useForm<PreviewQuery>()
  const customer = Form.useWatch('customer', form)
  const [lookup, setLookup] = useState('')
  const [planned, setPlanned] = useState(false)
  const load = useCallback((signal: AbortSignal) => getPreviewCatalog(lookup, signal), [lookup])
  const catalog = useAsyncResource(true, load, { requestKey: lookup })
  const groups = catalog.data?.groups ?? []
  const options = (values: string[]) => [...new Set(values)].map((value) => ({ value }))
  const versions = catalog.data?.component?.packages ?? []
  const selectComponent = (value: string) => {
    const next = value.trim()
    if (next !== lookup && /^[a-zA-Z0-9_-]*$/.test(next)) {
      if (lookup && !planned) form.setFieldValue('targetVersion', '')
      setLookup(next)
    }
  }
  const latest = catalog.data?.appVersion
  return (
    <Form form={form} layout="vertical" className="impact-form" autoComplete="off"
      onFinish={(values) => onApply({ ...values, id, planned })}>
      <Flex wrap align="center" gap={12} style={{ marginBottom: 12 }}>
        <Segmented aria-label="包来源" value={planned ? 'planned' : 'catalog'}
          options={[{ label: '已发布目录', value: 'catalog' }, { label: '拟发布包', value: 'planned' }]}
          onChange={(value) => { setPlanned(value === 'planned'); form.resetFields(['targetVersion', 'minimumHost']) }} />
        {latest && <Button size="small" type="link" onClick={() => form.setFieldValue('hostVersion', latest)}>
          填入最新主程序 {latest}
        </Button>}
        {id && <Link to={impactPath}>切换到全部工位</Link>}
      </Flex>
      <div className="impact-grid">
        <Form.Item name="hostVersion" label="目标主程序">
          <Input allowClear maxLength={43} placeholder="留空按各工位验收版" />
        </Form.Item>
        <Form.Item name="componentId" label="项目包或插件 ID" rules={[{ required: planned, message: '请指定组件 ID' }]}>
          <AutoComplete allowClear placeholder={planned ? '输入拟发布 ID' : '留空检查全部已登记组件'}
            options={(catalog.data?.components ?? []).map((p) => ({ value: p.id, label: p.id }))}
            filterOption={(s, o) => !!o?.value.toLowerCase().includes(s.toLowerCase())}
            onSelect={selectComponent} onClear={() => selectComponent('')}
            onBlur={() => selectComponent(form.getFieldValue('componentId') || '')} />
        </Form.Item>
        <Form.Item name="targetVersion" label="候选组件版本" rules={[{ required: planned, message: '请填写拟发布版本' }]}>
          <AutoComplete allowClear placeholder={planned ? '输入版本号' : '留空取目录最高版'}
            options={planned ? [] : versions.map((p) => ({
              value: p.version, label: p.version + ' · ' + (p.problem
                ? decisionLabels[p.problem] : packageSource[p.source] + (p.requiresVersion ? ' ≥ ' + p.requiresVersion : '')),
            }))} />
        </Form.Item>
        {planned && <Form.Item name="minimumHost" label="拟发布包最低主程序" preserve={false}>
          <Input allowClear maxLength={43} placeholder="留空表示无最低要求" />
        </Form.Item>}
      </div>
      <div className="impact-grid">
        <Form.Item name="currentVersion" label="单独试算起始组件版本" tooltip="同时填写目标主程序和组件 ID。该试算只针对手动输入，不会覆盖工位数据。">
          <Input allowClear maxLength={43} placeholder="可选，无工位也可试算" />
        </Form.Item>
        {!id && <>
          <Form.Item name="customer" label="指定客户">
            <AutoComplete allowClear placeholder="全部客户" options={options(groups.map((g) => g.customer))}
              filterOption={(s, o) => !!o?.value.includes(s)} />
          </Form.Item>
          <Form.Item name="project" label="指定项目">
            <AutoComplete allowClear placeholder="全部项目"
              options={options(groups.filter((g) => !customer || g.customer === customer).map((g) => g.project))}
              filterOption={(s, o) => !!o?.value.includes(s)} />
          </Form.Item>
          <Form.Item name="query" label="筛选工位">
            <Input allowClear maxLength={120} placeholder="客户、项目、工位或设备号" />
          </Form.Item>
        </>}
      </div>
      <Flex gap={8} wrap style={{ marginBottom: 8 }}>
          <Button type="primary" htmlType="submit">预演影响</Button>
          <Button onClick={() => {
            form.resetFields()
            setLookup('')
            setPlanned(false)
            onApply({ id })
          }}>重置</Button>
      </Flex>
      {catalog.data?.moreGroups && !id && <Typography.Text type="secondary">客户与项目仅列前 300 组，其余可输入全名。</Typography.Text>}
      {catalog.data?.moreComponents && <Typography.Text type="secondary">目录仅列前 200 个组件，其他组件可直接输入完整 ID。</Typography.Text>}
      {catalog.data?.component?.morePackages && <Typography.Text type="secondary">列表仅显示最新 100 个包，可手动填写更早版本。</Typography.Text>}
      <ResourceError {...catalog} />
    </Form>
  )
}

export function WorkstationImpact({ id }: { id: string }) {
  const mobile = usePhoneLayout()
  const [query, setQuery] = useState<PreviewQuery>({ id })
  const [page, setPage] = useState(1)
  const search = impactSearch(query, page)
  const load = useCallback((signal: AbortSignal) => getReleaseImpact(search, signal), [search])
  const resource = useAsyncResource(true, load, { requestKey: search })
  const data = resource.data
  const filtered = !!query.componentId?.trim()
  return (
    <Card size={mobile ? 'small' : 'default'} title="版本与工位范围" extra={<ResourceRefresh {...resource} label="刷新发布预演" />}>
      <Flex vertical gap={15}>
        <Typography.Text type="secondary">以在用工位的验收清单为准。只比较版本与包声明的最低宿主要求，不推断实际安装、不推送更新。拟发布包的版本和要求由你填写。</Typography.Text>
        <ImpactFilters id={id} onApply={(values) => {
          if (impactSearch(values, 1) === search) resource.reload()
          setQuery(values)
          setPage(1)
        }} />
        <ResourceError {...resource} />
        {resource.initialLoading && <Spin aria-label="正在预演" />}
        {data && <>
          <Flex vertical gap={4} role="status">
            <Typography.Text strong>{previewSummary(query)}</Typography.Text>
            <Typography.Text type="secondary">
              {query.customer && `客户“${query.customer}” · `}{query.project && `项目“${query.project}” · `}
              {query.query && `筛选“${query.query}” · `}共 {data.scopeTotal} 个在用工位，{data.scopeTotal - data.accepted} 个未登记基线。
              {filtered && `已验收的工位中，${data.registered} 个登记该组件，${data.accepted - data.registered} 个未登记。只列出已登记该组件的工位。`}
            </Typography.Text>
          </Flex>
          {!data.catalogReady && <Alert type="warning" showIcon message="组件索引未就绪，目录包及原包兼容性待核实。仍可按拟发布包的声明试算。" />}
          {data.manual && <div className="impact-result">
            <Typography.Text strong>单独试算 · 主程序 {query.hostVersion}（不计入工位数量）</Typography.Text>
            <ComponentResult value={data.manual} />
          </div>}
          {!data.items.length && <Empty image={Empty.PRESENTED_IMAGE_SIMPLE} description={filtered
            ? '暂无登记此组件的工位，请核对组件 ID 或试算起始版本。'
            : '暂无匹配的在用工位，可单独指定目标主程序、组件 ID 和起始版本试算。'} />}
          {data.items.map((station) => <StationResult key={station.id} value={station} />)}
          <Pagination current={page} total={data.total} pageSize={data.pageSize} simple={mobile}
            onChange={setPage} hideOnSinglePage showSizeChanger={false} />
        </>}
      </Flex>
    </Card>
  )
}
