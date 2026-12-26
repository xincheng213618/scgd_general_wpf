import { Alert, App, Button, Card, Descriptions, Form, Input, List, Space, Spin, Tag, Typography } from 'antd'
import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react'
import { Link, useOutletContext, useSearchParams } from 'react-router-dom'
import { AccountActivityCard } from '../components/AccountActivityCard'
import { AccountFeedbackDevices } from '../components/AccountFeedbackDevices'
import { AccountPasswordCard } from '../components/AccountPasswordCard'
import { AccountSessionsCard } from '../components/AccountSessionsCard'
import { AccountTwoFactorCard } from '../components/AccountTwoFactorCard'
import { ResourceError, ResourceRefresh } from '../components/ResourceRefresh'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { getAccountProfile, updateAccountProfile } from '../services/auth'
import type { AccountProfile } from '../types/site'
import { accountSections, type AccountContext } from '../utils/accountNavigation'
import { shortDate } from '../utils/format'
import { groupAccountPermissions } from '../utils/permissions'
import { shouldShowRegistrationWelcome } from '../utils/registrationPolicy'
import { userAccountOriginLabel } from '../utils/userAccounts'

interface ProfileFormValues {
  displayName?: string
  email?: string
}

export function AccountPage() {
  const { session, section, onSessionChanged } = useOutletContext<AccountContext>()
  const required = session.must_change_password === true
  return (
    <div className="account-stack">
      {required && (
        <Alert type="warning" showIcon message="请先修改临时密码"
          description="设置新密码后，账号已获授权的功能会自动恢复。"
          action={section !== 'password' && <Link to={accountSections.password.path}>立即修改</Link>} />
      )}
      {section === 'sessions' && <AccountSessionsCard passwordChangeRequired={required} />}
      {section === 'security' && <AccountTwoFactorCard key={session.username} />}
      {section === 'activity' && <AccountActivityCard />}
      {section === 'password' && <AccountPasswordCard session={session} onSessionChanged={onSessionChanged} />}
      {section === 'devices' && <AccountFeedbackDevices />}
      {(section === 'profile' || section === 'permissions') && <ProfileContent session={session} section={section} />}
    </div>
  )
}

function ProfileContent({ session, section }: Pick<AccountContext, 'session' | 'section'>) {
  const { message } = App.useApp()
  const [searchParams, setSearchParams] = useSearchParams()
  const authorizationChanged = searchParams.get('access') === 'updated'
  const [showRegistrationWelcome, setShowRegistrationWelcome] = useState(() => (
    shouldShowRegistrationWelcome(searchParams.get('welcome'))
  ))
  const loadProfile = useCallback(async (signal: AbortSignal) => {
    const result = await getAccountProfile(signal)
    if (result.username !== session.username) throw new Error('资料与当前登录账号不一致，请重试')
    return result
  }, [session.username])
  const profileResource = useAsyncResource(true, loadProfile)
  const profile = profileResource.data
  const [profileSubmitting, setProfileSubmitting] = useState(false)
  const mounted = useRef(false)
  useLayoutEffect(() => {
    mounted.current = true
    return () => { mounted.current = false }
  }, [])

  useEffect(() => {
    if (!showRegistrationWelcome || !searchParams.has('welcome')) return
    const next = new URLSearchParams(searchParams)
    next.delete('welcome')
    setSearchParams(next, { replace: true })
  }, [searchParams, setSearchParams, showRegistrationWelcome])

  const refresh = <ResourceRefresh {...profileResource} label="刷新个人资料" />
  return (
    <>
      <ResourceError {...profileResource} />
      {section === 'profile' && showRegistrationWelcome && (
        <Alert type="success" showIcon closable message="账号注册成功，欢迎使用 ColorVision"
          description="可以在这里完善昵称和邮箱，或在「登录会话」中检查账号登录情况。"
          onClose={() => setShowRegistrationWelcome(false)} />
      )}
      {authorizationChanged && (
        <Alert type="info" showIcon closable message="账号权限已更新"
          description={<>当前页面的访问权限已变更。<Link to={accountSections.permissions.path}>查看我的权限</Link></>}
          onClose={() => {
            const next = new URLSearchParams(searchParams)
            next.delete('access')
            setSearchParams(next, { replace: true })
          }} />
      )}
      {profileResource.initialLoading && <div role="status"><Spin size="small" /> 加载个人资料…</div>}
      {profile && (section === 'permissions' ? (
        <Card title={`我的权限 · ${profile.permission_details.length} 项`} extra={refresh}>
          <PermissionList profile={profile} />
        </Card>
      ) : (
        <Card id="edit-profile" title="个人资料" extra={refresh}>
          <Descriptions column={{ xs: 1, md: 2 }} size="small" style={{ marginBottom: 20 }}>
            <Descriptions.Item label="用户名">{profile.username}</Descriptions.Item>
            <Descriptions.Item label="账号来源">{profile.account_origin ? userAccountOriginLabel(profile.account_origin) : '服务配置'}</Descriptions.Item>
            <Descriptions.Item label="最近登录">{shortDate(profile.last_login_at || undefined)}</Descriptions.Item>
            <Descriptions.Item label="后台访问">{profile.can_access_admin ? <Link to="/admin">进入管理后台</Link> : '未授权'}</Descriptions.Item>
            <Descriptions.Item label="创建时间">{shortDate(profile.created_at || undefined)}</Descriptions.Item>
            <Descriptions.Item label="账号更新">{shortDate(profile.updated_at || undefined)}</Descriptions.Item>
            <Descriptions.Item label="密码更新">{profile.can_change_password ? shortDate(profile.password_changed_at || undefined) : '服务配置维护'}</Descriptions.Item>
            <Descriptions.Item label="功能权限"><Link to={accountSections.permissions.path}>查看 {profile.permission_details.length} 项权限</Link></Descriptions.Item>
          </Descriptions>
          {profile.can_edit_profile ? (
            <Form<ProfileFormValues>
              key={JSON.stringify([profile.display_name, profile.email])}
              layout="vertical"
              style={{ maxWidth: 520 }}
              initialValues={{ displayName: profile.display_name, email: profile.email }}
              onFinish={async (values) => {
                setProfileSubmitting(true)
                try {
                  const updated = await updateAccountProfile({
                    display_name: values.displayName?.trim() || '',
                    email: values.email?.trim() || '',
                  })
                  if (mounted.current) {
                    profileResource.updateData(() => updated)
                    message.success('个人资料已保存')
                  }
                } catch (error) {
                  if (mounted.current) message.error(error instanceof Error ? error.message : '个人资料保存失败')
                } finally {
                  if (mounted.current) setProfileSubmitting(false)
                }
              }}
            >
              <Form.Item name="displayName" label="昵称" rules={[{ max: 64, message: '昵称不能超过 64 个字符' }]}>
                <Input autoComplete="name" maxLength={64} />
              </Form.Item>
              <Form.Item name="email" label="邮箱" rules={[{ type: 'email', message: '请输入有效的邮箱地址' }]}>
                <Input autoComplete="email" maxLength={254} />
              </Form.Item>
              <Button type="primary" htmlType="submit" loading={profileSubmitting}>保存资料</Button>
            </Form>
          ) : (
            <Alert type="info" showIcon message="你已使用配置管理员账号登录" description={<>用户名和密码由服务器配置管理。你可以在<Link to={accountSections.security.path}>两步验证</Link>中绑定验证器应用。</>} />
          )}
        </Card>
      ))}
    </>
  )
}

function PermissionList({ profile }: { profile: AccountProfile }) {
  const groups = groupAccountPermissions(profile.permission_details)
  if (!groups.length) return <Typography.Text type="secondary">当前没有分配功能权限</Typography.Text>
  return (
    <div className="account-stack">
      {groups.map((group) => (
        <section key={group.category}>
          <Space>
            <Typography.Text strong>{group.category}</Typography.Text>
            <Tag>{group.permissions.length} 项</Tag>
          </Space>
          <List dataSource={group.permissions} rowKey="code" renderItem={(permission) => (
            <List.Item>
              <List.Item.Meta title={<>{permission.name} <Typography.Text code>{permission.code}</Typography.Text></>} description={permission.description} />
            </List.Item>
          )} />
        </section>
      ))}
    </div>
  )
}
