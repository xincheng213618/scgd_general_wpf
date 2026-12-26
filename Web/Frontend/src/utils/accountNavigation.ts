import type { AuthSession, AuthSessionUpdater } from '../types/site'

export const accountSections = {
  profile: { label: '个人资料', path: '/account' },
  sessions: { label: '登录会话', path: '/account?tab=sessions' },
  password: { label: '修改密码', path: '/account?tab=password' },
  security: { label: '两步验证', path: '/account?tab=security' },
  activity: { label: '账号活动', path: '/account?tab=activity' },
  permissions: { label: '我的权限', path: '/account?tab=permissions' },
  devices: { label: '反馈设备', path: '/account?tab=devices' },
  feedback: { label: '我的反馈', path: '/feedback' },
} as const

export type AccountSection = keyof typeof accountSections

export interface AccountContext {
  session: AuthSession
  onSessionChanged: AuthSessionUpdater
  section: AccountSection
}

export function visibleAccountSections(session: AuthSession): AccountSection[] {
  if (session.must_change_password) return ['password', 'sessions', 'activity']
  if (session.is_config_admin) return ['profile', 'security', 'activity', 'permissions']
  return ['profile', 'sessions', 'password', 'security', 'activity', 'permissions', 'devices', 'feedback']
}

export function resolveAccountSection(session: AuthSession, tab: string | null, hash: string): AccountSection {
  const target = hash === '#change-password' ? 'password' : hash === '#edit-profile' ? 'profile' : tab
  const sections = visibleAccountSections(session)
  return sections.find((section) => section !== 'feedback' && section === target) ?? sections[0]
}
