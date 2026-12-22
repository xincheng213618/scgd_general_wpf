import { SafetyOutlined } from '@ant-design/icons'
import { Alert, App, Button, Card, Form, Input, QRCode, Space, Spin, Tag, Typography } from 'antd'
import { useState } from 'react'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { beginFactorSetup, cancelFactorSetup, changeFactor, getFactorStatus } from '../services/auth'
import { ApiRequestError } from '../services/request'
import { ResourceError } from './ResourceRefresh'

type Action = 'setup' | 'confirm' | 'disable' | 'recovery'

const labels = {
  setup: '继续绑定',
  confirm: '确认开启',
  disable: '确认关闭',
  recovery: '重新生成恢复码',
}

export function AccountTwoFactorCard() {
  const { message } = App.useApp()
  const status = useAsyncResource(true, getFactorStatus)
  const [action, setAction] = useState<Action>()
  const [uri, setUri] = useState('')
  const [codes, setCodes] = useState<string[]>([])
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)

  function reset() {
    setError('')
    setUri('')
    setAction(undefined)
  }

  async function submit({ password, code }: { password?: string; code?: string }) {
    if (!action || busy) return
    setError('')
    setBusy(true)
    try {
      if (action === 'setup') {
        const pending = await beginFactorSetup(password ?? '')
        setUri(pending.uri)
        setAction('confirm')
        return
      }
      const result = await changeFactor(action, code?.trim() ?? '', password)
      setCodes(result.recovery_codes)
      reset()
      status.reload()
      message.success(action === 'recovery' ? '恢复码已更新' : result.enabled ? '已开启两步验证' : '已关闭两步验证')
    } catch (cause) {
      if (cause instanceof ApiRequestError && [409, 410].includes(cause.status)) {
        reset()
        status.reload()
      }
      setError(cause instanceof Error ? cause.message : '操作失败，请重试')
    } finally {
      setBusy(false)
    }
  }

  async function cancel() {
    setBusy(true)
    try {
      if (action === 'confirm') await cancelFactorSetup()
      reset()
    } catch {
      reset()
      setError('未能确认取消，尚未验证的二维码会在 5 分钟内失效。')
    } finally {
      setBusy(false)
    }
  }

  const enabled = status.data?.enabled
  return (
    <Card title={<Space><SafetyOutlined />两步验证
      {status.data && <Tag color={enabled ? 'success' : 'default'}>{enabled ? '已开启' : '未开启'}</Tag>}
    </Space>}>
      <div className="account-stack">
        <ResourceError {...status} />
        {status.loading && !status.data && <Spin />}
        {!window.isSecureContext && <Alert type="warning" showIcon message="当前连接未加密"
          description="绑定密钥、验证码和登录状态可能被截获。建议先切换到 HTTPS 或可信的加密通道。" />}
        {error && <Alert type="error" showIcon message={error} />}
        {codes.length > 0 ? (
          <>
            <Alert type="success" showIcon message="请保存这 8 组一次性恢复码"
              description="恢复码只显示一次。每组可代替一次动态验证，用后失效。请离线保存或存入密码管理器。手机和恢复码都丢失时，无法自行解除两步验证。" />
            <Typography.Paragraph copyable={{ text: codes.join('\n'), tooltips: ['复制全部', '已复制'] }}
              style={{ fontFamily: 'monospace', whiteSpace: 'pre-wrap', overflowWrap: 'anywhere', lineHeight: 2 }}>
              {codes.join('\n')}
            </Typography.Paragraph>
            <div><Button type="primary" onClick={() => setCodes([])}>我已保存恢复码</Button></div>
          </>
        ) : action ? (
          <Form key={action} layout="vertical" style={{ maxWidth: 460 }} onFinish={submit}
            onValuesChange={() => setError('')} disabled={busy}>
            {action === 'confirm' ? (
              <>
                <Typography.Title level={5}>使用验证器扫描二维码</Typography.Title>
                <Typography.Paragraph>在验证器应用中添加账号，然后在 5 分钟内输入首个动态码。请勿向他人展示二维码或密钥。</Typography.Paragraph>
                <QRCode value={uri} type="svg" size={224} errorLevel="M" bgColor="#fff" color="#000" />
                <details style={{ margin: '12px 0 20px' }}>
                  <summary style={{ cursor: 'pointer' }}>无法扫码？手动输入密钥</summary>
                  <Typography.Text code copyable style={{ overflowWrap: 'anywhere' }}>
                    {new URL(uri).searchParams.get('secret')}
                  </Typography.Text>
                  <div>基于时间 · 6 位 · 30 秒 · SHA1</div>
                </details>
              </>
            ) : (
              <>
                <Typography.Paragraph>
                  {action === 'setup' ? '先确认当前密码，再使用验证器应用扫码。验证首个动态码后才会开启。'
                    : action === 'disable' ? '关闭后只需密码即可登录，已有恢复码将全部失效。'
                      : '生成新恢复码后，之前保存的所有恢复码都会失效。'}
                </Typography.Paragraph>
                <Form.Item name="password" label="当前密码" rules={[{ required: true, message: '请输入当前密码' }]}>
                  <Input.Password autoComplete="current-password" />
                </Form.Item>
              </>
            )}
            {action !== 'setup' && <Form.Item name="code" label={action === 'confirm' ? '6 位动态验证码' : '动态验证码或一次性恢复码'}
              rules={action === 'confirm' ? [{ required: true, pattern: /^[0-9]{6}$/, message: '请输入 6 位动态码' }]
                : [{ required: true, whitespace: true, message: '请输入验证码或恢复码' }]}>
              <Input autoComplete="one-time-code" inputMode={action === 'confirm' ? 'numeric' : 'text'} maxLength={action === 'confirm' ? 6 : 64} />
            </Form.Item>}
            <Typography.Paragraph type="secondary">操作完成后，其他设备需要重新登录。</Typography.Paragraph>
            <Space>
              <Button htmlType="submit" type="primary" danger={action === 'disable'} loading={busy}>{labels[action]}</Button>
              <Button onClick={cancel}>取消</Button>
            </Space>
          </Form>
        ) : status.data && (
          <>
            <div>
              <Typography.Paragraph>
                {enabled ? '新登录需要密码和验证器应用中的 6 位动态码。保持登录期间无需重复验证。'
                  : '当前只需密码登录。开启两步验证后，每次新登录还需输入验证器应用中的 6 位动态码。'}
              </Typography.Paragraph>
              {enabled && <Typography.Text type={status.data.remaining < 2 ? 'warning' : 'secondary'}>
                剩余 {status.data.remaining} 组恢复码。更换手机前，请先关闭两步验证，再在新手机上重新绑定。
              </Typography.Text>}
            </div>
            <Space wrap>
              {enabled ? <>
                <Button disabled={status.loading} onClick={() => setAction('recovery')}>重新生成恢复码</Button>
                <Button disabled={status.loading} danger onClick={() => setAction('disable')}>关闭两步验证</Button>
              </> : <Button disabled={status.loading} type="primary" onClick={() => setAction('setup')}>开启两步验证</Button>}
            </Space>
          </>
        )}
      </div>
    </Card>
  )
}
