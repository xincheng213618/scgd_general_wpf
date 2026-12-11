import { Alert, App, Button, Card, Form, InputNumber, Modal, Radio, Space, Switch, Tag, Typography } from 'antd'
import { useEffect, useMemo, useRef, useState } from 'react'
import { ResourceError, ResourceRefresh } from '../components/ResourceRefresh'
import { useAsyncResource } from '../hooks/useAsyncResource'
import {
  getAccountSettings,
  getRetentionSettings,
  updateAccountSettings,
  updateRetentionSettings,
} from '../services/admin'
import { uploadContextSnapshots } from '../services/site'
import type { AccountSettingsValues, RetentionSettingsValues, UiDensity } from '../types/admin'
import {
  getRetentionSettingChanges,
  retentionSettingDefinitions,
  type RetentionSettingChange,
} from '../utils/operationalSettings'

function useSettingsDraft<T extends object>(saved: T | null) {
  const [form] = Form.useForm<T>()
  const draft = useRef<Partial<T>>({})

  useEffect(() => {
    if (!saved) return
    // Keep edits to individual fields when a refresh changes the saved values.
    for (const key of Object.keys(draft.current) as Array<keyof T>) {
      if (Object.is(draft.current[key], saved[key])) delete draft.current[key]
    }
    form.setFieldsValue({ ...saved, ...draft.current } as Parameters<typeof form.setFieldsValue>[0])
  }, [form, saved])

  function trackChanges(changes: Partial<T>) {
    if (!saved) return
    for (const key of Object.keys(changes) as Array<keyof T>) {
      if (Object.is(changes[key], saved[key])) delete draft.current[key]
      else draft.current[key] = changes[key]
    }
  }

  function clearDraft() {
    draft.current = {}
  }

  function restoreSaved() {
    clearDraft()
    form.resetFields()
  }

  return { form, trackChanges, clearDraft, restoreSaved }
}

function AccountSettingsCard() {
  const { message } = App.useApp()
  const resource = useAsyncResource(true, getAccountSettings)
  const saved = useMemo<AccountSettingsValues | null>(() => resource.data
    ? { public_registration_enabled: resource.data.public_registration_enabled }
    : null, [resource.data])
  const draft = useSettingsDraft(saved)
  const saveInFlight = useRef(false)
  const [pending, setPending] = useState<AccountSettingsValues | null>(null)
  const [saving, setSaving] = useState(false)
  const disabled = resource.loading || Boolean(resource.error) || pending !== null
  const enabling = pending?.public_registration_enabled === true

  function refresh() {
    if (!pending) resource.reload()
  }

  function save(values: AccountSettingsValues) {
    if (!saved || disabled || saveInFlight.current) return
    if (values.public_registration_enabled === saved.public_registration_enabled) {
      message.info('账号访问策略没有变化')
      return
    }

    setPending(values)
  }

  async function confirmSave() {
    if (!pending || saveInFlight.current) return
    saveInFlight.current = true
    setSaving(true)
    try {
      const response = await updateAccountSettings(pending)
      draft.clearDraft()
      resource.updateData(() => response)
      message.success(`公开注册已${response.public_registration_enabled ? '开启' : '关闭'}，无需重启服务`)
      setPending(null)
    } catch (error) {
      message.error(error instanceof Error ? error.message : '保存账号访问策略失败')
    } finally {
      saveInFlight.current = false
      setSaving(false)
    }
  }

  return (
    <Card
      title="账号访问策略"
      extra={<ResourceRefresh {...resource} reload={refresh} label="刷新账号访问策略" disabled={pending !== null} />}
      loading={resource.initialLoading}
    >
      <Space direction="vertical" size={16} className="page-stack">
        <ResourceError {...resource} reload={refresh} />
        {saved && (
          <>
            <Alert
              type={saved.public_registration_enabled ? 'warning' : 'success'}
              showIcon
              message={saved.public_registration_enabled ? '公开注册已开启' : '公开注册已关闭'}
              description="该策略只控制自助注册。现有账号、登录状态以及管理员在账号管理页创建账号的能力不会受到影响。"
            />
            <Form<AccountSettingsValues>
              form={draft.form}
              layout="vertical"
              initialValues={saved}
              onValuesChange={draft.trackChanges}
              onFinish={save}
              disabled={disabled}
            >
              <Form.Item
                name="public_registration_enabled"
                valuePropName="checked"
                label="允许公开注册"
                extra="关闭时，登录页不显示注册入口，服务端注册接口同时返回拒绝。"
              >
                <Switch />
              </Form.Item>
              <Space wrap>
                <Button onClick={draft.restoreSaved}>恢复当前值</Button>
                <Button type="primary" htmlType="submit" loading={saving}>保存账号策略</Button>
              </Space>
            </Form>
          </>
        )}
      </Space>
      <Modal
        open={pending !== null}
        title={enabling ? '确认开放公开注册？' : '确认关闭公开注册？'}
        okText={enabling ? '确认开放' : '确认关闭'}
        cancelText="取消"
        okButtonProps={{ danger: enabling }}
        cancelButtonProps={{ disabled: saving }}
        confirmLoading={saving}
        maskClosable={false}
        closable={!saving}
        keyboard={!saving}
        destroyOnHidden
        onOk={() => void confirmSave()}
        onCancel={() => setPending(null)}
      >
        {enabling
          ? '任何能访问站点的人都可以创建普通账号并使用文件中转。管理员权限仍只能由管理员授予。'
          : '注册入口会立即隐藏，注册接口也会拒绝请求；现有账号仍可正常登录。'}
      </Modal>
    </Card>
  )
}

function RetentionSettingsCard({ sessionScope }: { sessionScope: object | null }) {
  const { message } = App.useApp()
  const resource = useAsyncResource(true, getRetentionSettings)
  const settings = resource.data
  const draft = useSettingsDraft(settings?.values ?? null)
  const saveInFlight = useRef(false)
  const [pending, setPending] = useState<{
    values: RetentionSettingsValues
    changes: RetentionSettingChange[]
  } | null>(null)
  const [saving, setSaving] = useState(false)
  const disabled = resource.loading || Boolean(resource.error) || pending !== null
  const decreasesRetention = pending?.changes.some((change) => change.decreasesRetention)

  function refresh() {
    if (!pending) resource.reload()
  }

  function save(values: RetentionSettingsValues) {
    if (!settings || disabled || saveInFlight.current) return
    const changes = getRetentionSettingChanges(settings.values, values)
    if (changes.length === 0) {
      message.info('保留策略没有变化')
      return
    }

    setPending({ values, changes })
  }

  async function confirmSave() {
    if (!pending || saveInFlight.current) return
    saveInFlight.current = true
    setSaving(true)
    try {
      const response = await updateRetentionSettings(pending.values)
      if (response.values.plugin_package_keep_count !== settings?.values.plugin_package_keep_count) {
        uploadContextSnapshots.clear(sessionScope)
      }
      draft.clearDraft()
      resource.updateData(() => response)
      message.success('运维保留策略已保存，无需重启服务')
      setPending(null)
    } catch (error) {
      message.error(error instanceof Error ? error.message : '保存运维保留策略失败')
    } finally {
      saveInFlight.current = false
      setSaving(false)
    }
  }

  return (
    <Card
      title="运维保留策略"
      extra={<ResourceRefresh {...resource} reload={refresh} label="刷新运维保留策略" disabled={pending !== null} />}
      loading={resource.initialLoading}
    >
      <Space direction="vertical" size={16} className="page-stack">
        <ResourceError {...resource} reload={refresh} />
        {settings && (
          <Form<RetentionSettingsValues>
            form={draft.form}
            layout="vertical"
            initialValues={settings.values}
            onValuesChange={draft.trackChanges}
            onFinish={save}
            disabled={disabled}
          >
            <div className="retention-settings-grid">
              {retentionSettingDefinitions.map((definition) => {
                const limit = settings.limits[definition.key]
                return (
                  <Form.Item
                    key={definition.key}
                    name={definition.key}
                    label={definition.label}
                    className="retention-setting-field"
                    extra={`${definition.description} ${definition.applies}生效。`}
                    rules={[{
                      required: true,
                      type: 'integer',
                      min: limit.minimum,
                      max: limit.maximum,
                      message: `请输入 ${limit.minimum} 至 ${limit.maximum} 的整数`,
                    }]}
                  >
                    <InputNumber
                      min={limit.minimum}
                      max={limit.maximum}
                      precision={0}
                      addonAfter={definition.unit}
                      style={{ width: '100%' }}
                    />
                  </Form.Item>
                )
              })}
            </div>
            <Space wrap>
              <Button onClick={draft.restoreSaved}>恢复当前值</Button>
              <Button type="primary" htmlType="submit" loading={saving}>保存保留策略</Button>
            </Space>
          </Form>
        )}
      </Space>
      <Modal
        open={pending !== null}
        title="确认更新运维保留策略？"
        width="min(560px, calc(100vw - 32px))"
        okText="确认保存"
        cancelText="取消"
        okButtonProps={{ danger: decreasesRetention }}
        cancelButtonProps={{ disabled: saving }}
        confirmLoading={saving}
        maskClosable={false}
        closable={!saving}
        keyboard={!saving}
        destroyOnHidden
        onOk={() => void confirmSave()}
        onCancel={() => setPending(null)}
      >
        <Space direction="vertical" size={8} className="page-stack">
          {pending?.changes.map((change) => (
            <Typography.Text key={change.key}>
              {change.label}：{change.before} → {change.after} {change.unit}
            </Typography.Text>
          ))}
          {decreasesRetention && (
            <Typography.Text type="danger">
              保留范围已缩小；旧数据会在对应发布或清理任务下次执行时删除。
            </Typography.Text>
          )}
        </Space>
      </Modal>
    </Card>
  )
}

export function SettingsPage({
  density,
  setDensity,
  sessionScope,
}: {
  density: UiDensity
  setDensity: (density: UiDensity) => void
  sessionScope: object | null
}) {
  const { message } = App.useApp()
  return (
    <Space direction="vertical" size={16} className="page-stack">
      <Card title="外观设置">
        <Form<{ density: UiDensity }>
          key={density}
          layout="horizontal"
          initialValues={{ density }}
          onFinish={(values) => {
            setDensity(values.density)
            message.success('外观偏好已保存')
          }}
        >
          <Form.Item name="density" label="信息密度">
            <Radio.Group options={[
              { label: '标准', value: 'middle' },
              { label: '紧凑', value: 'small' },
            ]} />
          </Form.Item>
          <Button type="primary" htmlType="submit">保存偏好</Button>
        </Form>
      </Card>
      <AccountSettingsCard />
      <RetentionSettingsCard sessionScope={sessionScope} />
      <Card title="生效范围" extra={<Tag color="green">保存后无需重启</Tag>}>
        <Typography.Paragraph type="secondary">
          信息密度保存在当前浏览器中。账号访问策略和运维保留策略保存在服务端配置中。
        </Typography.Paragraph>
      </Card>
    </Space>
  )
}
