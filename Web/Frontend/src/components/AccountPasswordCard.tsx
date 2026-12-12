import { App, Button, Card, Form, Input, Typography } from 'antd'
import { useLayoutEffect, useRef, useState } from 'react'
import { changeAccountPassword } from '../services/auth'
import type { AccountContext } from '../utils/accountNavigation'
import { sessionAfterPasswordChange } from '../utils/authSecurity'
import { ACCOUNT_PASSWORD_CHANGE_HELP, MAX_ACCOUNT_PASSWORD_LENGTH, accountPasswordChangeValidationMessage } from '../utils/userAccounts'

interface PasswordFormValues {
  currentPassword: string
  newPassword: string
  confirmPassword: string
}

export function AccountPasswordCard({ session, onSessionChanged }: Pick<AccountContext, 'session' | 'onSessionChanged'>) {
  const { message } = App.useApp()
  const passwordChangeRequired = session.must_change_password === true
  const [passwordForm] = Form.useForm<PasswordFormValues>()
  const [submitting, setSubmitting] = useState(false)
  const mounted = useRef(false)

  useLayoutEffect(() => {
    mounted.current = true
    return () => { mounted.current = false }
  }, [])

  return (
    <Card id="change-password" title={passwordChangeRequired ? '设置新密码' : '修改密码'}>
      <Typography.Paragraph type="secondary">保存后会退出其他登录会话，保留当前登录。</Typography.Paragraph>
      <Form
        form={passwordForm}
        layout="vertical"
        style={{ maxWidth: 520 }}
        onFinish={async (values) => {
          setSubmitting(true)
          try {
            const result = await changeAccountPassword({
              current_password: values.currentPassword,
              new_password: values.newPassword,
            })
            if (mounted.current) {
              passwordForm.resetFields()
              message.success(passwordChangeRequired
                ? '新密码已生效，账号功能已恢复'
                : '密码已修改，其他登录会话已失效')
            }
            // A tab switch may unmount the form before the server finishes changing the password.
            if (passwordChangeRequired !== result.must_change_password) {
              const synchronized = await onSessionChanged()
              if (!synchronized && mounted.current) {
                await onSessionChanged(sessionAfterPasswordChange(session, result))
              }
            }
          } catch (error) {
            if (mounted.current) message.error(error instanceof Error ? error.message : '密码修改失败')
          } finally {
            if (mounted.current) setSubmitting(false)
          }
        }}
      >
        <Form.Item name="currentPassword" label="当前密码" rules={[{ required: true, message: '请输入当前密码' }]}>
          <Input.Password autoComplete="current-password" />
        </Form.Item>
        <Form.Item
          name="newPassword"
          label="新密码"
          extra={ACCOUNT_PASSWORD_CHANGE_HELP}
          dependencies={['currentPassword']}
          rules={[
            { required: true, message: '请输入新密码' },
            ({ getFieldValue }) => ({
              validator(_, value) {
                if (!value) return Promise.resolve()
                const error = accountPasswordChangeValidationMessage(
                  getFieldValue('currentPassword'),
                  value,
                )
                return error ? Promise.reject(new Error(error)) : Promise.resolve()
              },
            }),
          ]}
        >
          <Input.Password
            autoComplete="new-password"
            maxLength={MAX_ACCOUNT_PASSWORD_LENGTH * 2}
          />
        </Form.Item>
        <Form.Item
          name="confirmPassword"
          label="确认新密码"
          dependencies={['newPassword']}
          rules={[
            { required: true, message: '请再次输入新密码' },
            ({ getFieldValue }) => ({
              validator(_, value) {
                return !value || getFieldValue('newPassword') === value
                  ? Promise.resolve()
                  : Promise.reject(new Error('两次输入的密码不一致'))
              },
            }),
          ]}
        >
          <Input.Password
            autoComplete="new-password"
            maxLength={MAX_ACCOUNT_PASSWORD_LENGTH * 2}
          />
        </Form.Item>
        <Button type="primary" htmlType="submit" loading={submitting}>保存新密码</Button>
      </Form>
    </Card>
  )
}
