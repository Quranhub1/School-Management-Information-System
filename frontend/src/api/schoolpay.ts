import { getAccessToken } from './auth'
import { readApiErrorMessage } from './errors'

export interface SchoolPayConnectionStatus {
  configured: boolean
  status: string
  schoolCode?: string | null
  baseUrl?: string | null
  lastTestedAt?: string | null
  lastSyncAt?: string | null
  lastError?: string | null
}

async function request<T>(path: string, init?: RequestInit): Promise<T> {
  const token = getAccessToken()
  const response = await fetch(`${(import.meta.env.VITE_API_BASE_URL as string | undefined)?.replace(/\/$/, '') ?? ''}${path}`, {
    ...init,
    headers: {
      Accept: 'application/json',
      'Content-Type': 'application/json',
      ...(token ? { Authorization: `Bearer ${token}` } : {}),
    },
  })
  if (!response.ok) throw new Error(await readApiErrorMessage(response))
  return response.json() as Promise<T>
}

export const getSchoolPayConnection = () =>
  request<SchoolPayConnectionStatus>('/api/schoolpay/configuration')

export const connectSchoolPay = (input: { schoolCode: string; apiPassword: string; environment: 'production' | 'uat' }) =>
  request<SchoolPayConnectionStatus>('/api/schoolpay/connect', {
    method: 'POST',
    body: JSON.stringify(input),
  })
