import { LockOutlined, SaveOutlined, SafetyCertificateOutlined, UndoOutlined } from '@ant-design/icons'
import { Alert, App, Button, Card, Checkbox, Col, Popconfirm, Row, Space, Spin, Tag, Typography } from 'antd'
import { useRef, useState } from 'react'
import { ResourceError, ResourceRefresh } from '../components/ResourceRefresh'
import { useAsyncResource } from '../hooks/useAsyncResource'
import { getPermissionMatrix, updateRolePermissions } from '../services/admin'
import type { PermissionDefinition, PermissionMatrix, RolePermissionItem } from '../types/admin'
import {
  changePermissionSelection,
  isPermissionRevisionConflict,
  permissionUpdateSuccessMessage,
  reviewPermissionSelection,
  summarizePermissionChanges,
} from '../utils/permissions'

function RolePermissionCard({
  role,
  matrix,
  saving,
  disabled,
  onSave,
}: {
  role: RolePermissionItem
  matrix: PermissionMatrix
  saving: boolean
  disabled: boolean
  onSave: (permissions: string[]) => Promise<boolean>
}) {
  const [draft, setDraft] = useState<{
    revision: string
    original: string[]
    selected: string[]
  } | null>(null)
  const permissionNames = new Map(matrix.permissions.map((permission) => [permission.code, permission.name]))
  if (draft && draft.revision !== role.revision) {
    const changes = summarizePermissionChanges(draft.original, draft.selected)
    const remaining = changePermissionSelection(role.permissions, changes.removed, false)
    const selected = changePermissionSelection(remaining, changes.added.filter((code) => permissionNames.has(code)), true)
    setDraft({ revision: role.revision, original: role.permissions, selected })
  }
  const selected = draft?.selected ?? role.permissions
  const setSelected = (selection: string[]) => setDraft({
    revision: role.revision, original: role.permissions, selected: selection,
  })
  const grouped = new Map<string, PermissionDefinition[]>()
  matrix.permissions.forEach((permission) => {
    const items = grouped.get(permission.category) ?? []
    items.push(permission)
    grouped.set(permission.category, items)
  })
  const categories = [...grouped.entries()]
  const changes = summarizePermissionChanges(role.permissions, selected)
  const unchanged = changes.added.length === 0 && changes.removed.length === 0
  const allPermissionCodes = matrix.permissions.map((permission) => permission.code)
  const selectedSet = new Set(selected)
  const removedNames = changes.removed.map((code) => permissionNames.get(code) ?? code)
  const addedNames = changes.added.map((code) => permissionNames.get(code) ?? code)
  const removesHighRiskPermission = changes.highRiskRemoved.length > 0
  const selectionReview = reviewPermissionSelection(selected)

  return (
    <Card
      title={(
        <Space>
          {role.editable ? <SafetyCertificateOutlined /> : <LockOutlined />}
          <span>{role.name}</span>
          <Tag color={role.code === 'admin' ? 'red' : 'blue'}>{role.code}</Tag>
        </Space>
      )}
      extra={(
        <Space wrap>
          <Tag>数据库账号：启用 {role.active_member_count} / 共 {role.member_count}</Tag>
          {role.editable ? (
            <Popconfirm
              title={removesHighRiskPermission ? '确认移除关键权限？' : `确认保存${role.name}权限？`}
              description={(
                <Space direction="vertical" size={2}>
                  <Typography.Text>
                    保存后将立即影响 {role.active_member_count} 个启用账号（共 {role.member_count} 个）。
                  </Typography.Text>
                  {addedNames.length > 0 && (
                    <Typography.Text>新增：{addedNames.join('、')}</Typography.Text>
                  )}
                  {removedNames.length > 0 && (
                    <Typography.Text type={removesHighRiskPermission ? 'danger' : undefined}>
                      移除：{removedNames.join('、')}
                    </Typography.Text>
                  )}
                  {removesHighRiskPermission && (
                    <Typography.Text type="danger" strong>
                      相关账号可能立即失去后台或权限管理入口，包括当前登录的注册用户。
                    </Typography.Text>
                  )}
                </Space>
              )}
              okText="确认保存"
              cancelText="取消"
              okButtonProps={{ danger: removesHighRiskPermission, disabled }}
              onConfirm={async () => {
                if (await onSave(selected)) setDraft(null)
              }}
            >
              <Button
                type="primary"
                icon={<SaveOutlined />}
                loading={saving}
                disabled={disabled || unchanged}
              >
                保存权限
              </Button>
            </Popconfirm>
          ) : <Tag>固定全权</Tag>}
        </Space>
      )}
    >
      <Typography.Paragraph type="secondary">{role.description}</Typography.Paragraph>
      <Space wrap size={[8, 8]} style={{ marginBottom: 20 }}>
        <Tag color={unchanged ? 'default' : 'orange'}>
          已选 {selected.length} / {matrix.permissions.length}
        </Tag>
        {role.editable && (
          <Space wrap size={[8, 8]}>
            <Button
              size="small"
              disabled={disabled || selected.length === matrix.permissions.length}
              onClick={() => setSelected(changePermissionSelection(selected, allPermissionCodes, true))}
            >
              全部选择
            </Button>
            <Button
              size="small"
              disabled={disabled || selected.length === 0}
              onClick={() => setSelected(changePermissionSelection(selected, allPermissionCodes, false))}
            >
              全部清空
            </Button>
            <Button
              size="small"
              icon={<UndoOutlined />}
              disabled={disabled || unchanged}
              onClick={() => setDraft(null)}
            >
              撤销未保存更改
            </Button>
            {!unchanged && (
              <Tag color="orange">未保存：新增 {changes.added.length}，移除 {changes.removed.length}</Tag>
            )}
          </Space>
        )}
      </Space>
      {role.editable && !unchanged && (
        <Alert
          type={selectionReview.warnings.length > 0 ? 'warning' : 'success'}
          showIcon
          message={selectionReview.canAccessAdmin
            ? `保存后可进入 ${selectionReview.accessibleAdminRoutes.length} 个后台页面`
            : '保存后将关闭注册用户的后台入口'}
          description={selectionReview.warnings.length > 0 ? (
            <Space direction="vertical" size={2}>
              {selectionReview.warnings.map((warning) => (
                <Typography.Text key={warning}>{warning}</Typography.Text>
              ))}
            </Space>
          ) : '未发现会阻断 Web 管理操作的权限组合。'}
          style={{ marginBottom: 20 }}
        />
      )}
      <Space direction="vertical" size={20} style={{ width: '100%' }}>
        {categories.map(([category, permissions]) => {
          const categoryCodes = permissions.map((permission) => permission.code)
          const selectedCategoryCount = categoryCodes.filter((code) => selectedSet.has(code)).length
          return (
            <section key={category}>
              <Space align="center" style={{ marginBottom: 12 }}>
                <Checkbox
                  checked={selectedCategoryCount === categoryCodes.length}
                  indeterminate={selectedCategoryCount > 0 && selectedCategoryCount < categoryCodes.length}
                  disabled={!role.editable || disabled}
                  onChange={(event) => setSelected(changePermissionSelection(
                    selected,
                    categoryCodes,
                    event.target.checked,
                  ))}
                >
                  <Typography.Text strong>{category}</Typography.Text>
                </Checkbox>
                <Tag>{selectedCategoryCount} / {categoryCodes.length}</Tag>
              </Space>
              <Row gutter={[12, 12]}>
                {permissions.map((permission) => (
                  <Col xs={24} md={12} xl={8} key={permission.code}>
                    <Card size="small">
                      <Checkbox
                        checked={selectedSet.has(permission.code)}
                        disabled={!role.editable || disabled}
                        onChange={(event) => setSelected(changePermissionSelection(
                          selected,
                          [permission.code],
                          event.target.checked,
                        ))}
                      >
                        <Space direction="vertical" size={0}>
                          <Typography.Text strong>{permission.name}</Typography.Text>
                          <Typography.Text type="secondary">{permission.description}</Typography.Text>
                          <Typography.Text code>{permission.code}</Typography.Text>
                        </Space>
                      </Checkbox>
                    </Card>
                  </Col>
                ))}
              </Row>
            </section>
          )
        })}
      </Space>
    </Card>
  )
}

export function PermissionsPage({ onPermissionsChanged }: { onPermissionsChanged?: () => Promise<boolean> }) {
  const { message } = App.useApp()
  const resource = useAsyncResource(true, getPermissionMatrix)
  const matrix = resource.data
  const [savingRole, setSavingRole] = useState<string | null>(null)
  const saveInFlight = useRef(false)

  function refreshMatrix() {
    if (!saveInFlight.current) resource.reload()
  }

  const disabled = resource.loading || savingRole !== null || Boolean(resource.error)

  return (
    <Space direction="vertical" size={16} className="page-stack">
      <Card size="small" title="角色权限" extra={(
        <ResourceRefresh {...resource} reload={refreshMatrix} label="刷新权限矩阵" disabled={savingRole !== null} />
      )}>
        <Typography.Text type="secondary">管理员角色拥有固定权限，其他角色的调整保存后立即生效。</Typography.Text>
      </Card>
      <ResourceError {...resource} reload={refreshMatrix} />
      {resource.initialLoading && <Spin tip="加载权限配置…" />}
      {matrix?.roles.map((role) => (
        <RolePermissionCard
          key={role.code}
          role={role}
          matrix={matrix}
          saving={savingRole === role.code}
          disabled={disabled}
          onSave={async (permissions) => {
            if (saveInFlight.current || disabled) return false
            saveInFlight.current = true
            setSavingRole(role.code)
            try {
              const updated = await updateRolePermissions(role.code, permissions, role.revision)
              resource.updateData(() => updated)
              let sessionRefreshed = true
              try {
                sessionRefreshed = (await onPermissionsChanged?.()) !== false
              } catch {
                sessionRefreshed = false
              }
              const feedback = permissionUpdateSuccessMessage(
                role.name,
                updated.change,
                sessionRefreshed,
              )
              if (sessionRefreshed) message.success(feedback)
              else message.warning(feedback)
              return true
            } catch (error) {
              if (isPermissionRevisionConflict(error)) {
                resource.reload()
                message.warning('权限已被其他管理员修改，正在刷新配置。未保存的更改会保留，请核对后重试。')
              } else {
                message.error(error instanceof Error ? error.message : '权限更新失败')
              }
              return false
            } finally {
              saveInFlight.current = false
              setSavingRole(null)
            }
          }}
        />
      ))}
    </Space>
  )
}
