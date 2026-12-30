import { MinusCircleOutlined, PlusOutlined } from '@ant-design/icons'
import { Alert, AutoComplete, Button, Flex, Form, Input, Modal, Select, Typography } from 'antd'
import { useCallback, useState } from 'react'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { getDeviceUpdateOverview } from '../services/admin'
import { createStation, getPreviewCatalog, recordAcceptance, updateStation } from '../services/workstations'
import type { AcceptanceBaseline, ProjectGroup, WorkstationDetail, WorkstationProfile, WorkstationSaved } from '../types/workstations'
import { updateDeviceIdentity } from '../utils/updateDevices'
import { baselineFields, shortDeviceId, stationFields, stationTitle } from '../utils/workstations'

interface EditorActions {
  onClose: () => void
  onSaved: (result: WorkstationSaved) => void
}

function useCommit({ onSaved, onClose }: EditorActions) {
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState('')
  const commit = async (save: () => Promise<WorkstationSaved>) => {
    if (saving) return
    setSaving(true)
    setError('')
    try {
      onSaved(await save())
    } catch (e) {
      setError(e instanceof Error ? e.message : '保存失败，请重试')
    } finally {
      setSaving(false)
    }
  }
  return {
    saving, error, commit,
    modal: {
      open: true, maskClosable: false, confirmLoading: saving, closable: !saving, keyboard: !saving,
      cancelText: '取消', cancelButtonProps: { disabled: saving }, onCancel: onClose,
    },
  }
}

function DevicePicker({ value, onChange }: { value?: string | null; onChange?: (id: string | null) => void }) {
  const [search, setSearch] = useState('')
  const query = search.trim()
  const load = useCallback((signal: AbortSignal) =>
    getDeviceUpdateOverview({ page: 1, pageSize: 25, machine: query }, true, signal), [query])
  const { data, loading, error, reload } = useAsyncResource(true, load, { requestKey: query })
  const options = (data?.items ?? []).map((device) => ({
    value: device.deviceId, label: `${updateDeviceIdentity(device).title} · ${shortDeviceId(device.deviceId)}`,
  }))
  if (value && !options.some((item) => item.value === value)) {
    options.unshift({ value, label: shortDeviceId(value) })
  }
  return (
    <Flex vertical gap={5}>
      <Select showSearch allowClear value={value ?? undefined} filterOption={false} onSearch={setSearch}
        loading={loading} options={options} placeholder="按机器名、显示名或完整设备号搜索，可暂不绑定"
        aria-label="绑定更新设备号"
        onChange={(id) => { setSearch(''); onChange?.(id ?? null) }}
        notFoundContent={loading ? '正在查找设备…' : '未找到设备'} />
      {value && <Typography.Text type="secondary" copyable style={{ overflowWrap: 'anywhere' }}>{value}</Typography.Text>}
      {error && <Alert type="warning" message={error} action={<Button onClick={reload}>重试</Button>} />}
      {data && data.total > 25 && <Typography.Text type="secondary">显示前 25 个独立设备号，可继续输入缩小范围。</Typography.Text>}
    </Flex>
  )
}

export function WorkstationEditor({ current, groups, deviceId, ...actions }: EditorActions & {
  current?: WorkstationDetail; groups: ProjectGroup[]; deviceId?: string
}) {
  const [form] = Form.useForm<WorkstationProfile>()
  const { saving, commit, error, modal } = useCommit(actions)
  const customer = Form.useWatch('customer', form)
  const initial = current ? stationFields(current) : { customer: '', project: '', name: '', notes: '', deviceId: deviceId ?? null }
  const title = current?.archived ? '恢复工位' : current ? '编辑工位档案' : '新建工位档案'
  const suggestions = (items: string[]) => [...new Set(items)].map((value) => ({ value }))
  return (
    <Modal {...modal} title={title} width={590} okText={current?.archived ? '恢复并保存' : '保存档案'} onOk={() => form.submit()}>
      <Form layout="vertical" form={form} initialValues={initial} disabled={saving} autoComplete="off"
        onFinish={(profile) => void commit(() => current
          ? updateStation(current.id, current.revision, { ...stationFields(profile), archived: false })
          : createStation(stationFields(profile)))}>
        <div className="station-grid">
          <Form.Item name="customer" label="客户" rules={[{ required: true, whitespace: true, message: '请填写客户名称' }]}>
            <AutoComplete maxLength={100} options={suggestions(groups.map((g) => g.customer))}
              placeholder="选择或填写客户" filterOption={(s, o) => !!o?.value.includes(s)} />
          </Form.Item>
          <Form.Item name="project" label="项目" rules={[{ required: true, whitespace: true, message: '请填写项目名称' }]}>
            <AutoComplete maxLength={100} options={suggestions(groups.filter((g) => !customer || g.customer === customer).map((g) => g.project))}
              placeholder="选择或填写项目" filterOption={(s, o) => !!o?.value.includes(s)} />
          </Form.Item>
        </div>
        <Form.Item name="name" label="工位名称" rules={[{ required: true, whitespace: true, message: '请填写工位名称' }]}>
          <Input maxLength={100} placeholder="例如 2 号检测工位" />
        </Form.Item>
        <Form.Item name="deviceId" label="绑定更新设备号" extra="按完整设备号关联。不要仅凭同名电脑、IP 或同一账号判断归属。">
          <DevicePicker />
        </Form.Item>
        <Form.Item name="notes" label="工位备注">
          <Input.TextArea rows={3} maxLength={1000} showCount placeholder="记录用途或维护信息，请勿填写远程代码、密钥或密码。" />
        </Form.Item>
      </Form>
      {(current?.baseline || current?.archived) && <Alert type="info" showIcon
        message="更换设备号、客户、项目或恢复工位后，请重新登记基线。之前的记录仍可在档案历史查看。" />}
      {error && <Alert type="error" showIcon message={error} />}
    </Modal>
  )
}

const versionRules = [
  { required: true, message: '请填写版本' },
  { pattern: /^\d{1,10}(?:\.\d{1,10}){1,3}$/, message: '请填 2 至 4 段数字版本号' },
]
const loadCatalog = (signal: AbortSignal) => getPreviewCatalog('', signal)

export function AcceptanceEditor({ station, ...actions }: EditorActions & { station: WorkstationDetail }) {
  const [form] = Form.useForm<AcceptanceBaseline>()
  const { error, saving, commit, modal } = useCommit(actions)
  const catalog = useAsyncResource(true, loadCatalog)
  return (
    <Modal {...modal} title="登记验收基线" width={760} okText="确认登记" onOk={() => form.submit()}>
      <Form form={form} layout="vertical" initialValues={baselineFields(station.baseline)} disabled={saving}
        autoComplete="off" onFinish={(values) => void commit(() => recordAcceptance(station.id, station.revision, values))}>
        <Typography.Paragraph type="secondary">{stationTitle(station)} ·
          {station.baseline ? ' 已带入上次验收清单，请逐项核对。保存后保留上次记录。' : ' 请按现场实际验收结果填写，下载过的包未必已安装。'}
        </Typography.Paragraph>
        <div className="station-grid">
          <Form.Item name="acceptedOn" label="验收日期" rules={[{ required: true, message: '请填写验收日期' }]}>
            <Input type="date" />
          </Form.Item>
          <Form.Item name="appVersion" label="验收主程序版本" rules={versionRules}>
            <Input maxLength={43} placeholder={station.reportedVersion && station.reportedPeriod === 'after'
              ? `最近上报 ${station.reportedVersion}，请核对` : '例如 1.4.18.204'} />
          </Form.Item>
        </div>
        <Form.List name="components">
          {(fields, { add, remove }) => (
            <Flex vertical gap={10} className="acceptance-packages">
              <Typography.Text strong>项目包与插件</Typography.Text>
              {fields.map((field, index) => (
                <div className="acceptance-component" key={field.key}>
                  <Form.Item name={[field.name, 'kind']} rules={[{ required: true }]}>
                    <Select aria-label={`组件 ${index+1} 类型`} options={[{ value: 'project', label: '项目包' }, { value: 'plugin', label: '插件' }]} />
                  </Form.Item>
                  <Form.Item name={[field.name, 'id']} rules={[{ required: true, pattern: /^[a-zA-Z0-9_-]+$/, message: '请核对组件 ID' }]}>
                    <AutoComplete aria-label={`组件 ${index+1} ID`} placeholder="组件 ID" options={catalog.data?.components.map((c) => ({ value: c.id }))}
                      filterOption={(input, option) => !!option?.value.toLowerCase().includes(input.toLowerCase())} />
                  </Form.Item>
                  <Form.Item name={[field.name, 'version']} rules={versionRules}>
                    <Input aria-label={`组件 ${index+1} 验收版本`} maxLength={43} placeholder="验收版本" />
                  </Form.Item>
                  <Button type="text" danger aria-label={`移除组件 ${index+1}`} icon={<MinusCircleOutlined />} onClick={() => remove(field.name)} />
                </div>
              ))}
              <Button type="dashed" icon={<PlusOutlined />} disabled={saving || fields.length >= 64}
                onClick={() => add({ kind: 'plugin', id: '', version: '' })}>添加组件</Button>
              {(!catalog.data?.catalogReady && !catalog.initialLoading) && (
                <Typography.Text type="secondary">暂时无法读取组件目录，可手动填写组件 ID。</Typography.Text>
              )}
            </Flex>
          )}
        </Form.List>
        <Form.Item name="templates" label="模板标识">
          <Select mode="tags" open={false} tokenSeparators={[',', '，']} placeholder="输入标识后按回车，可添加多个模板" />
        </Form.Item>
        <Form.Item name="notes" label="验收记录">
          <Input.TextArea maxLength={1000} rows={2} placeholder="记录本次验收范围、结果与注意事项，勿填写凭据。" />
        </Form.Item>
        {error && <Alert type="error" showIcon message={error} />}
      </Form>
    </Modal>
  )
}
