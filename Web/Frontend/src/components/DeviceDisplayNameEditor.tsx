import { EditOutlined } from '@ant-design/icons'
import { Alert, Button, Flex, Input, Modal, Typography } from 'antd'
import { useState } from 'react'
import { saveDeviceDisplayName } from '../services/admin'
import { ApiRequestError } from '../services/request'
import type { DeviceUpdateOverviewItem } from '../types/admin'

export function DeviceDisplayNameEditor({ device, reload }: { device: DeviceUpdateOverviewItem, reload: () => void }) {
  const [draft, setDraft] = useState<{ name: string, original: string | null } | null>(null)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState<{ message: string, conflict: boolean } | null>(null)
  const { machineName, feedbackSummary } = device
  if (!machineName || !feedbackSummary) return null
  const current = feedbackSummary.machineDisplayName ?? null
  const changedElsewhere = draft && draft.original !== current
  const canSave = !!draft?.name.trim() && draft.name.trim() !== current && !saving

  async function save() {
    if (!canSave || !machineName || !draft) return
    setSaving(true)
    setError(null)
    try {
      await saveDeviceDisplayName(device.deviceId, { machineName, previousDisplayName: current, displayName: draft.name.trim() })
      setDraft(null)
      reload()
    } catch (err) {
      const conflict = err instanceof ApiRequestError && err.status === 409
      if (conflict) reload()
      setError({ conflict, message: err instanceof ApiRequestError ? err.message : '保存失败，请检查网络后重试。' })
    } finally {
      setSaving(false)
    }
  }

  return (
    <>
      <Button type="link" size="small" style={{ paddingInline: 2 }} icon={<EditOutlined />}
        title="编辑显示名" aria-label={`编辑显示名 · ${machineName}`}
        onClick={() => { setError(null); setDraft({ name: current ?? '', original: current }) }}>
        编辑
      </Button>
      {draft && (
        <Modal open title="编辑显示名" confirmLoading={saving} okText={changedElsewhere ? '确认覆盖最新名称' : '保存'}
          cancelText="取消" okButtonProps={{ disabled: !canSave }} cancelButtonProps={{ disabled: saving }}
          closable={!saving} maskClosable={false} keyboard={!saving} onCancel={() => setDraft(null)} onOk={save}>
          <Flex vertical gap={12}>
            <Typography.Text>Windows 机器名 <strong>{machineName}</strong></Typography.Text>
            <Input autoFocus aria-label="设备显示名" value={draft.name} maxLength={80} showCount disabled={saving}
              placeholder="输入客户或工位简称" onChange={(event) => setDraft({ ...draft, name: event.target.value })}
              onPressEnter={(event) => { if (!event.nativeEvent.isComposing && !changedElsewhere) void save() }} />
            <Typography.Text type="secondary">
              保存到《机器备注.md》的“设备显示名”列。同名机器共用此名称，请勿填写远程代码或密码。
            </Typography.Text>
            {changedElsewhere && <Alert type="warning" showIcon message={`共享表已更新，当前显示名为“${current || '未填写'}”。请核对后再保存。`} />}
            {error && !(error.conflict && changedElsewhere) && <Alert type="error" showIcon message={error.message} />}
          </Flex>
        </Modal>
      )}
    </>
  )
}
