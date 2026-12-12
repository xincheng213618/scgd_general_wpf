import { CheckCircleOutlined, DeleteOutlined, EditOutlined, KeyOutlined, LogoutOutlined, MoreOutlined, PlusOutlined, SafetyCertificateOutlined, StopOutlined, WarningOutlined } from '@ant-design/icons'
import {
  ModalForm,
  ProFormSelect,
  ProFormText,
  type ActionType,
  type ColumnsState,
  type ProColumns,
} from '@ant-design/pro-components'
import { Alert, App, Badge, Button, Dropdown, Flex, Modal, Popconfirm, Popover, Space, Tag, Typography, type MenuProps } from 'antd'
import { useRef, useState, type Key } from 'react'
import { useLocation, useNavigate, useSearchParams } from 'react-router-dom'
import { CompactSearchProTable } from '../components/CompactSearchProTable'
import { ResourceError, ResourceRefresh } from '../components/ResourceRefresh'
import { UserDetailsDrawer } from '../components/UserDetailsDrawer'
import { usePhoneLayout } from '../hooks/usePhoneLayout'
import { useTableResource } from '../hooks/useTableResource'
import {
  bulkUserSecurityAction,
  createUserAccount,
  deleteUserAccount,
  listUsers,
  requireUserPasswordChange,
  resetUserPassword,
  revokeUserSessions,
  setUserEnabled,
  updateUserProfile,
  updateUserRole,
} from '../services/admin'
import type {
  CreateUserPayload,
  UserAccount,
  UserAccountOrigin,
  UserAccountPage,
  UserAccountStatus,
  UserBulkSecurityAction,
  UserListParams,
  UserPasswordState,
  UserRecoveryState,
  UserRole,
} from '../types/admin'
import { createSessionSnapshotCache } from '../utils/sessionSnapshots'
import {
  ACCOUNT_PASSWORD_HELP,
  MAX_ACCOUNT_PASSWORD_LENGTH,
  accountStatusSuccessMessage,
  accountPasswordValidationMessage,
  bulkSecurityActionResultMessage,
  canDeleteUserAccount,
  canManageUserAccount,
  forceLogoutSuccessMessage,
  passwordChangeRequiredSuccessMessage,
  passwordResetSuccessMessage,
  resolveUserListEntryFilters,
  resolveUserListSort,
  retryableBulkSecurityUserIds,
  USER_ROLE_OPTIONS,
  userAccountOriginLabel,
  userDeletionSuccessMessage,
  userDetailsTargetId,
  userRoleLabel,
} from '../utils/userAccounts'
import { shortDate } from '../utils/format'
import './UsersPage.css'

interface CreateUserFormValues extends CreateUserPayload {
  confirmPassword: string
}

interface PasswordResetFormValues {
  password: string
  confirmPassword: string
}

interface ProfileFormValues {
  display_name?: string
  email?: string
}

const passwordRules = [
  { required: true, message: '请输入密码' },
  {
    validator(_: unknown, value: string) {
      if (!value) return Promise.resolve()
      const error = accountPasswordValidationMessage(value)
      return error ? Promise.reject(new Error(error)) : Promise.resolve()
    },
  },
]

function confirmationRules(passwordField: string) {
  return [
    { required: true, message: '请再次输入密码' },
    ({ getFieldValue }: { getFieldValue: (name: string) => unknown }) => ({
      validator(_: unknown, value: string) {
        if (!value || getFieldValue(passwordField) === value) return Promise.resolve()
        return Promise.reject(new Error('两次输入的密码不一致'))
      },
    }),
  ]
}

type ColumnPreferences = Record<string, ColumnsState>

const desktopColumns: ColumnPreferences = {
  display_name: { show: false },
  email: { show: false },
  password_recovery_requested_at: { show: false },
}

const phoneColumns: ColumnPreferences = {
  ...desktopColumns,
  role: { show: false },
  is_active: { show: false },
  active_session_count: { show: false },
  account_origin: { show: false },
  created_at: { show: false },
  last_login_at: { show: false },
}

function AccountListSummary({ summary, query }: { summary: UserAccountPage['summary']; query: UserListParams | null }) {
  const filters = [
    query?.query?.trim(),
    query?.role && userRoleLabel(query.role),
    query?.origin && userAccountOriginLabel(query.origin),
    query?.status && (query.status === 'active' ? '启用' : '停用'),
    query?.passwordState && (query.passwordState === 'pending' ? '待改密' : '密码正常'),
    query?.recoveryState && (query.recoveryState === 'pending' ? '找回申请待处理' : '无待处理申请'),
  ].filter(Boolean)
  return (
    <div className="account-list-summary">
      <Flex wrap align="center" gap="small">
        <strong>全部账号 {summary.total}</strong>
        <span>启用 {summary.active}</span>
        <span>停用 {summary.inactive}</span>
        {summary.pending_password_changes > 0 && <Tag color="gold">待改密 {summary.pending_password_changes}</Tag>}
        {summary.pending_password_recovery > 0 && <Tag color="red">找回申请 {summary.pending_password_recovery}</Tag>}
        <Popover
          trigger="click"
          title="全部账号分布"
          content={(
            <Flex vertical gap={4}>
              <span>普通用户 {summary.users} · 研发只读 {summary.developers} · 管理员 {summary.admins}</span>
              <span>公开注册 {summary.self_registered} · 管理员创建 {summary.administrator_created} · 历史账号 {summary.legacy}</span>
            </Flex>
          )}
        >
          <Button type="link" size="small">角色与来源</Button>
        </Popover>
      </Flex>
      {filters.length > 0 && <div className="account-list-filters">当前筛选 {filters.join(' · ')}</div>}
    </div>
  )
}

const accountSnapshots = createSessionSnapshotCache<UserAccountPage>()

interface UsersPageProps {
  sessionScope: object | null
  canViewDevices: boolean
}

export function UsersPage(props: UsersPageProps) {
  const [searchParams] = useSearchParams()
  const entryFilters = resolveUserListEntryFilters(searchParams)
  // ProTable applies form initial values only when the table mounts.
  return <UsersPageContent key={JSON.stringify(entryFilters)} entryFilters={entryFilters} {...props} />
}

function UsersPageContent({ entryFilters, sessionScope, canViewDevices }: UsersPageProps & {
  entryFilters: ReturnType<typeof resolveUserListEntryFilters>
}) {
  const { message, modal } = App.useApp()
  const [confirmations, contextHolder] = Modal.useModal()
  const isPhone = usePhoneLayout()
  const [desktopVisibility, setDesktopVisibility] = useState(desktopColumns)
  const [phoneVisibility, setPhoneVisibility] = useState(phoneColumns)
  const visibility = isPhone ? phoneVisibility : desktopVisibility
  const actionRef = useRef<ActionType>(null)
  const [passwordTarget, setPasswordTarget] = useState<UserAccount | null>(null)
  const [profileTarget, setProfileTarget] = useState<UserAccount | null>(null)
  const location = useLocation()
  const navigate = useNavigate()
  const detailsTargetId = userDetailsTargetId(new URLSearchParams(location.search))
  const resource = useTableResource(listUsers, actionRef, { owner: sessionScope, snapshots: accountSnapshots })
  const summary = resource.data?.summary
  const refreshAccounts = resource.reloadAfterMutation
  const [selectedRowKeys, setSelectedRowKeys] = useState<Key[]>([])
  const [bulkAction, setBulkAction] = useState<UserBulkSecurityAction | null>(null)

  function showDetails(id: number | null, userTab: 'profile' | 'sessions' = 'profile') {
    const search = new URLSearchParams(location.search)
    if (id === null) search.delete('userId')
    else search.set('userId', String(id))
    navigate({ pathname: location.pathname, search: search.toString(), hash: location.hash }, {
      replace: true,
      state: { ...location.state, userTab },
    })
  }

  async function runBulkSecurityAction(action: UserBulkSecurityAction) {
    setBulkAction(action)
    try {
      const result = await bulkUserSecurityAction(selectedRowKeys.map(Number), action)
      const resultMessage = bulkSecurityActionResultMessage(result)
      const retryableUserIds = retryableBulkSecurityUserIds(result)
      if (result.failed > 0) {
        modal.warning({
          title: resultMessage,
          content: (
            <Space direction="vertical" size={4} style={{ marginTop: 12 }}>
              {result.results.filter((item) => item.status === 'failed').map((item) => (
                <Typography.Text key={item.user_id}>
                  {item.username || `账号 #${item.user_id}`}：{item.error || '操作失败'}
                </Typography.Text>
              ))}
              {retryableUserIds.length > 0 && (
                <Typography.Text type="secondary">
                  已保留 {retryableUserIds.length} 个可重试账号的选择，请检查后直接重试。
                </Typography.Text>
              )}
            </Space>
          ),
        })
      } else {
        message.success(resultMessage)
      }
      setSelectedRowKeys(retryableUserIds)
      refreshAccounts()
    } catch (error) {
      message.error(error instanceof Error ? error.message : '批量安全操作失败')
    } finally {
      setBulkAction(null)
    }
  }

  function confirmAccountAction(options: {
    title: string
    content: string
    okText: string
    danger?: boolean
    run: () => Promise<string>
  }) {
    confirmations.confirm({
      title: options.title,
      content: options.content,
      okText: options.okText,
      cancelText: '取消',
      okButtonProps: { danger: options.danger },
      onOk: async () => {
        try {
          message.success(await options.run())
          refreshAccounts()
        } catch (error) {
          message.error(error instanceof Error ? error.message : '账号操作失败')
          throw error
        }
      },
    })
  }

  function accountMenu(record: UserAccount): MenuProps['items'] {
    if (!canManageUserAccount(record)) return []
    const items: MenuProps['items'] = [
      { key: 'edit', label: '编辑资料', icon: <EditOutlined />, onClick: () => setProfileTarget(record) },
      { key: 'reset', label: '重置密码', icon: <KeyOutlined />, onClick: () => setPasswordTarget(record) },
    ]
    if (record.is_current) return items
    if (!record.must_change_password) {
      items.push({
        key: 'require', label: '要求改密', icon: <WarningOutlined />,
        onClick: () => confirmAccountAction({
          title: `要求 ${record.username} 下次登录时修改密码？`,
          content: '现有登录会话会立即失效。用户需用原密码重新登录并设置新密码。',
          okText: '要求改密',
          run: async () => {
            const result = await requireUserPasswordChange(record.id)
            return passwordChangeRequiredSuccessMessage(result.sessions_revoked, result.login_failure_sources_cleared)
          },
        }),
      })
    }
    if (record.active_session_count > 0) {
      items.push({
        key: 'revoke', label: '强制下线', icon: <LogoutOutlined />,
        onClick: () => confirmAccountAction({
          title: `强制下线 ${record.username}？`,
          content: `将立即注销该账号的 ${record.active_session_count} 个有效登录会话，账号启用状态保持不变。`,
          okText: '强制下线',
          danger: true,
          run: async () => forceLogoutSuccessMessage((await revokeUserSessions(record.id)).revoked),
        }),
      })
    }
    const statusAction = record.is_active ? '停用' : '启用'
    items.push({
      key: 'role', label: '调整角色', icon: <SafetyCertificateOutlined />,
      children: USER_ROLE_OPTIONS.filter((option) => option.value !== record.role).map(({ label, value }) => ({
        key: value, label: `设为${label}`,
        onClick: () => confirmAccountAction({
          title: `将 ${record.username} 设为${label}？`,
          content: '角色变更后，该账号已有登录会话会失效。',
          okText: '确认调整',
          run: async () => {
            await updateUserRole(record.id, value)
            return `账号已设为${label}，旧登录会话已失效`
          },
        }),
      })),
    }, { type: 'divider' }, {
      key: 'status', label: `${statusAction}账号`, danger: Boolean(record.is_active),
      icon: record.is_active ? <StopOutlined /> : <CheckCircleOutlined />,
      onClick: () => confirmAccountAction({
        title: `${statusAction}账号 ${record.username}？`,
        content: record.is_active
          ? '停用后，已有登录会话会失效，待处理找回申请和登录失败记录会同步清理。'
          : '重新启用不会恢复旧登录会话，并会清理停用期间产生的登录失败记录。',
        okText: statusAction,
        danger: Boolean(record.is_active),
        run: async () => accountStatusSuccessMessage(await setUserEnabled(record.id, !record.is_active)),
      }),
    })
    if (canDeleteUserAccount(record)) {
      items.push({
        key: 'delete', label: '删除账号', danger: true, icon: <DeleteOutlined />,
        onClick: () => confirmAccountAction({
          title: `永久删除账号 ${record.username}？`,
          content: '数据库账号、登录会话和密码找回记录会被永久删除。审计记录保留，用户名之后可以重新注册。',
          okText: '永久删除',
          danger: true,
          run: async () => {
            const result = await deleteUserAccount(record.id, record.username)
            setSelectedRowKeys((keys) => keys.filter((key) => Number(key) !== record.id))
            return userDeletionSuccessMessage(result)
          },
        }),
      })
    }
    return items
  }

  const columns: ProColumns<UserAccount>[] = [
    {
      title: '账号关键词',
      dataIndex: 'q',
      hideInTable: true,
      order: 3,
      fieldProps: {
        allowClear: true,
        placeholder: '用户名、昵称或邮箱',
        maxLength: 100,
      },
    },
    {
      title: '密码状态',
      dataIndex: 'password_state',
      hideInTable: true,
      order: 1,
      valueType: 'select',
      valueEnum: {
        pending: { text: '待改密' },
        ready: { text: '密码正常' },
      },
    },
    {
      title: '找回状态',
      dataIndex: 'recovery_state',
      hideInTable: true,
      order: 0,
      valueType: 'select',
      valueEnum: {
        pending: { text: '等待处理' },
        none: { text: '无待处理申请' },
      },
    },
    {
      title: '用户名',
      dataIndex: 'username',
      width: isPhone ? 144 : 182,
      search: false,
      sorter: true,
      render: (_, record) => (
        <div className="account-list-identity">
          <Flex align="center" gap={6}>
            <Typography.Text strong copyable>{record.username}</Typography.Text>
            {visibility.display_name?.show === false && record.display_name && (
              <Typography.Text type="secondary" className="account-nickname" ellipsis={{ tooltip: record.display_name }}>
                {record.display_name}
              </Typography.Text>
            )}
          </Flex>
          {visibility.email?.show === false && record.email && (
            <Typography.Text type="secondary" ellipsis={{ tooltip: record.email }} copyable>{record.email}</Typography.Text>
          )}
          {(record.is_config_admin || record.is_current || record.must_change_password || record.password_recovery_pending) && (
            <Flex wrap gap={4}>
              {record.is_config_admin && <Tag>配置管理员</Tag>}
              {record.is_current && <Tag color="processing">当前账号</Tag>}
              {record.must_change_password && <Tag color="gold">待改密</Tag>}
              {record.password_recovery_pending && <Tag color="red">找回申请</Tag>}
            </Flex>
          )}
          {isPhone && (
            <Flex align="center" wrap gap={6}>
              {visibility.role?.show === false && <span>{userRoleLabel(record.role)}</span>}
              {visibility.is_active?.show === false && <Badge status={record.is_active ? 'success' : 'default'} text={record.is_active ? '启用' : '停用'} />}
              {visibility.active_session_count?.show === false && <span>登录会话 {record.active_session_count}</span>}
            </Flex>
          )}
        </div>
      ),
    },
    {
      title: '昵称',
      dataIndex: 'display_name',
      ellipsis: true,
      width: 150,
      search: false,
      sorter: true,
      renderText: (value) => value || '—',
    },
    {
      title: '邮箱',
      dataIndex: 'email',
      ellipsis: true,
      copyable: true,
      width: 220,
      search: false,
      sorter: true,
      renderText: (value) => value || '—',
    },
    {
      title: '角色',
      dataIndex: 'role',
      width: 104,
      valueType: 'select',
      sorter: true,
      valueEnum: {
        user: { text: '普通用户' },
        developer: { text: '研发只读' },
        admin: { text: '管理员' },
      },
      render: (_, record) => (
        <Tag color={record.role === 'admin' ? 'blue' : record.role === 'developer' ? 'purple' : 'default'}>
          {userRoleLabel(record.role)}
        </Tag>
      ),
    },
    {
      title: '状态',
      dataIndex: 'is_active',
      width: 86,
      valueType: 'select',
      sorter: true,
      valueEnum: {
        active: { text: '启用' },
        inactive: { text: '停用' },
      },
      render: (_, record) => (
        <Badge status={record.is_active ? 'success' : 'default'} text={record.is_active ? '启用' : '停用'} />
      ),
    },
    {
      title: '登录会话',
      tooltip: '同一台设备可以有多个有效登录会话。',
      dataIndex: 'active_session_count',
      width: 124,
      search: false,
      sorter: true,
      render: (_, record) => (
        <Button type="link" size="small" aria-label={`查看 ${record.username} 的登录会话`}
          onClick={() => showDetails(record.id, 'sessions')}>
          {record.active_session_count}
        </Button>
      ),
    },
    {
      title: '找回申请',
      dataIndex: 'password_recovery_requested_at',
      width: 180,
      search: false,
      sorter: true,
      render: (_, record) => record.password_recovery_pending ? (
        <Space direction="vertical" size={0}>
          <Tag color="red">等待处理 · {record.password_recovery_request_count || 1} 次</Tag>
          <Typography.Text type="secondary">{shortDate(record.password_recovery_requested_at || undefined)}</Typography.Text>
        </Space>
      ) : <Typography.Text type="secondary">—</Typography.Text>,
    },
    {
      title: '来源',
      dataIndex: 'account_origin',
      width: 106,
      order: 2,
      valueType: 'select',
      sorter: true,
      valueEnum: {
        self_registered: { text: '公开注册' },
        administrator_created: { text: '管理员创建' },
        legacy: { text: '历史账号' },
      },
      render: (_, record) => userAccountOriginLabel(record.account_origin),
    },
    {
      title: '创建时间',
      dataIndex: 'created_at',
      width: 112,
      valueType: 'dateTime',
      search: false,
      sorter: true,
      defaultSortOrder: 'descend',
    },
    {
      title: '最近登录',
      dataIndex: 'last_login_at',
      width: 112,
      valueType: 'dateTime',
      search: false,
      sorter: true,
    },
    {
      title: '操作',
      key: 'actions',
      valueType: 'option',
      width: isPhone ? 88 : 100,
      fixed: 'right',
      render: (_, record) => (
        <Flex align="center" gap={4}>
          <Button
            type="link"
            size="small"
            aria-label={`查看 ${record.username} 的详情`}
            onClick={() => showDetails(record.id)}
          >
            详情
          </Button>
          {canManageUserAccount(record) && (
            <Dropdown autoFocus trigger={['click']} menu={{ items: accountMenu(record), triggerSubMenuAction: 'click' }}>
              <Button type="text" size="small" icon={<MoreOutlined />} aria-label={`${record.username} 的更多操作`} aria-haspopup="menu" />
            </Dropdown>
          )}
        </Flex>
      ),
    },
  ]

  return (
    <Space direction="vertical" size={16} className="page-stack account-list">
      {contextHolder}
      <ResourceError {...resource} />
      <CompactSearchProTable<UserAccount>
        actionRef={actionRef}
        rowKey="id"
        columns={columns}
        columnsState={{
          defaultValue: isPhone ? phoneColumns : desktopColumns,
          value: visibility,
          onChange: isPhone ? setPhoneVisibility : setDesktopVisibility,
        }}
        dataSource={resource.data?.items ?? []}
        request={(params, sort) => resource.run({
          current: params.current,
          pageSize: params.pageSize,
          query: params.q as string | undefined,
          role: params.role as UserRole | undefined,
          origin: params.account_origin as UserAccountOrigin | undefined,
          status: params.is_active as UserAccountStatus | undefined,
          passwordState: params.password_state as UserPasswordState | undefined,
          recoveryState: params.recovery_state as UserRecoveryState | undefined,
          ...resolveUserListSort(sort),
        })}
        search={{ labelWidth: 'auto' }}
        form={{ initialValues: entryFilters }}
        rowSelection={{
          selectedRowKeys,
          onChange: (keys) => setSelectedRowKeys(keys),
          getCheckboxProps: (record) => ({
            disabled: record.is_current || !canManageUserAccount(record),
          }),
        }}
        pagination={{
          defaultPageSize: 20,
          showSizeChanger: true,
          showTotal: (total) => `筛选结果共 ${total} 个账号`,
        }}
        options={{ density: true, fullScreen: true, reload: false, setting: true }}
        cardBordered
        scroll={{ x: isPhone ? 264 : 958 }}
        headerTitle={isPhone ? undefined : '账号列表'}
        tableViewRender={(_, table) => (
          <>
            {summary && <AccountListSummary summary={summary} query={resource.query ?? null} />}
            {table}
          </>
        )}
        tableAlertOptionRender={false}
        tableAlertRender={({ onCleanSelected }) => (
          <Space wrap>
            <Typography.Text>已选 {selectedRowKeys.length} 个账号</Typography.Text>
            <Popconfirm
              title={`确认要求选中的 ${selectedRowKeys.length} 个账号下次登录修改密码？`}
              description="这些账号的现有登录会话会立即失效，但密码本身不会被管理员改写。"
              okText="确认要求改密"
              onConfirm={() => runBulkSecurityAction('require_password_change')}
            >
              <Button
                icon={<WarningOutlined aria-hidden="true" />}
                loading={bulkAction === 'require_password_change'}
                disabled={bulkAction !== null}
              >
                批量要求改密
              </Button>
            </Popconfirm>
            <Popconfirm
              title={`确认强制下线选中的 ${selectedRowKeys.length} 个账号？`}
              description="将注销所选账号的全部有效登录会话，账号启用状态保持不变。"
              okText="确认强制下线"
              onConfirm={() => runBulkSecurityAction('force_logout')}
            >
              <Button
                danger
                icon={<LogoutOutlined aria-hidden="true" />}
                loading={bulkAction === 'force_logout'}
                disabled={bulkAction !== null}
              >
                批量强制下线
              </Button>
            </Popconfirm>
            <Button type="link" size="small" onClick={onCleanSelected}>清空选择</Button>
          </Space>
        )}
        toolBarRender={() => [
          <ResourceRefresh key="refresh-accounts" {...resource} label="刷新账号列表" />,
          <ModalForm<CreateUserFormValues>
            key="create-user"
            title="创建账号"
            trigger={(
              <Button type="primary" icon={<PlusOutlined aria-hidden="true" />}>创建账号</Button>
            )}
            modalProps={{ destroyOnHidden: true }}
            initialValues={{ role: 'user' }}
            onFinish={async (values) => {
              try {
                await createUserAccount({
                  username: values.username.trim(),
                  password: values.password,
                  role: values.role,
                  display_name: values.display_name?.trim() || '',
                  email: values.email?.trim() || '',
                })
                message.success('账号已创建；用户首次登录须修改初始密码')
                refreshAccounts()
                return true
              } catch (error) {
                message.error(error instanceof Error ? error.message : '账号创建失败')
                return false
              }
            }}
          >
            <ProFormText
              name="username"
              label="用户名"
              extra="3-32 位字母、数字、下划线、点或连字符"
              rules={[
                { required: true, message: '请输入用户名' },
                { pattern: /^[A-Za-z0-9_.-]{3,32}$/, message: '用户名格式不正确' },
              ]}
            />
            <ProFormText
              name="display_name"
              label="昵称"
              fieldProps={{ maxLength: 64 }}
              rules={[{ max: 64, message: '昵称不能超过 64 个字符' }]}
            />
            <ProFormText
              name="email"
              label="邮箱"
              fieldProps={{ type: 'email', maxLength: 254 }}
              rules={[{ type: 'email', message: '请输入有效的邮箱地址' }]}
            />
            <ProFormText.Password
              name="password"
              label="初始密码"
              extra={ACCOUNT_PASSWORD_HELP}
              fieldProps={{ maxLength: MAX_ACCOUNT_PASSWORD_LENGTH * 2 }}
              rules={passwordRules}
            />
            <ProFormText.Password
              name="confirmPassword"
              label="确认密码"
              dependencies={['password']}
              fieldProps={{ maxLength: MAX_ACCOUNT_PASSWORD_LENGTH * 2 }}
              rules={confirmationRules('password')}
            />
            <ProFormSelect
              name="role"
              label="角色"
              options={USER_ROLE_OPTIONS}
              fieldProps={{ optionRender: (option) => (
                <Space direction="vertical" size={0}>
                  <span>{option.label}</span>
                  <Typography.Text type="secondary">{option.data.description}</Typography.Text>
                </Space>
              ) }}
              rules={[{ required: true, message: '请选择角色' }]}
            />
          </ModalForm>,
        ]}
      />
      <ModalForm<ProfileFormValues>
        key={profileTarget?.id ?? 'closed-profile-edit'}
        open={Boolean(profileTarget)}
        title={profileTarget ? `编辑 ${profileTarget.username} 的资料` : '编辑账号资料'}
        modalProps={{ destroyOnHidden: true }}
        initialValues={{
          display_name: profileTarget?.display_name || '',
          email: profileTarget?.email || '',
        }}
        onOpenChange={(open) => {
          if (!open) setProfileTarget(null)
        }}
        onFinish={async (values) => {
          if (!profileTarget) return false
          try {
            await updateUserProfile(profileTarget.id, {
              display_name: values.display_name?.trim() || '',
              email: values.email?.trim() || '',
            })
            message.success('账号资料已更新')
            setProfileTarget(null)
            refreshAccounts()
            return true
          } catch (error) {
            message.error(error instanceof Error ? error.message : '账号资料更新失败')
            return false
          }
        }}
      >
        <ProFormText
          name="display_name"
          label="昵称"
          fieldProps={{ maxLength: 64 }}
          rules={[{ max: 64, message: '昵称不能超过 64 个字符' }]}
        />
        <ProFormText
          name="email"
          label="邮箱"
          fieldProps={{ type: 'email', maxLength: 254 }}
          rules={[{ type: 'email', message: '请输入有效的邮箱地址' }]}
        />
      </ModalForm>
      <ModalForm<PasswordResetFormValues>
        key={passwordTarget?.id ?? 'closed-password-reset'}
        open={Boolean(passwordTarget)}
        title={passwordTarget ? `重置 ${passwordTarget.username} 的密码` : '重置密码'}
        modalProps={{ destroyOnHidden: true }}
        onOpenChange={(open) => {
          if (!open) setPasswordTarget(null)
        }}
        onFinish={async (values) => {
          if (!passwordTarget) return false
          try {
            const result = await resetUserPassword(passwordTarget.id, values.password)
            message.success(passwordResetSuccessMessage(
              result.current_session_preserved,
              result.password_recovery_requests_resolved,
              result.login_failure_sources_cleared,
            ))
            setPasswordTarget(null)
            refreshAccounts()
            return true
          } catch (error) {
            message.error(error instanceof Error ? error.message : '密码重置失败')
            return false
          }
        }}
      >
        <Alert
          type="warning"
          showIcon
          message={passwordTarget?.is_current
            ? '提交后，其他登录会话会立即失效'
            : '提交后，现有登录会话会立即失效；该账号下次登录须先修改临时密码'}
          style={{ marginBottom: 16 }}
        />
        <ProFormText.Password
          name="password"
          label="新密码"
          extra={ACCOUNT_PASSWORD_HELP}
          fieldProps={{ maxLength: MAX_ACCOUNT_PASSWORD_LENGTH * 2 }}
          rules={passwordRules}
        />
        <ProFormText.Password
          name="confirmPassword"
          label="确认新密码"
          dependencies={['password']}
          fieldProps={{ maxLength: MAX_ACCOUNT_PASSWORD_LENGTH * 2 }}
          rules={confirmationRules('password')}
        />
      </ModalForm>
      {detailsTargetId !== null && (
        <UserDetailsDrawer
          key={detailsTargetId}
          targetId={detailsTargetId}
          canViewDevices={canViewDevices}
          initialTab={location.state?.userTab === 'sessions' ? 'sessions' : 'profile'}
          onResetPassword={(account) => {
            showDetails(null)
            setPasswordTarget(account)
          }}
          onClose={() => showDetails(null)}
        />
      )}
    </Space>
  )
}
