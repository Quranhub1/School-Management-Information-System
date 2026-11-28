import { useEffect, useMemo, useState } from 'react'
import type { FormEvent } from 'react'
import { connectSchoolPay, getSchoolPayConnection, type SchoolPayConnectionStatus } from '../api/schoolpay'
import { notify } from './GlobalNotifications'

const formatDate = (value?: string | null) => value
  ? new Date(value).toLocaleString()
  : 'Not yet'

export function SchoolPayConnectionPanel() {
  const [connection, setConnection] = useState<SchoolPayConnectionStatus | null>(null)
  const [schoolCode, setSchoolCode] = useState('')
  const [apiPassword, setApiPassword] = useState('')
  const [environment, setEnvironment] = useState<'production' | 'uat'>('production')
  const [loading, setLoading] = useState(true)
  const [connecting, setConnecting] = useState(false)
  const [error, setError] = useState('')

  const callbackUrl = useMemo(() => {
    const apiBase = (import.meta.env.VITE_API_BASE_URL as string | undefined)?.replace(/\/$/, '')
    return apiBase ? `${apiBase}/api/schoolpay/webhook` : 'Set VITE_API_BASE_URL to the public HTTPS SMIS API URL'
  }, [])
  const callbackReady = callbackUrl.startsWith('https://')

  async function refresh() {
    try {
      const status = await getSchoolPayConnection()
      setConnection(status)
      if (status.schoolCode) setSchoolCode(status.schoolCode)
      if (status.baseUrl?.includes('uatpaymentapi')) setEnvironment('uat')
    } catch (err) {
      const message = err instanceof Error ? err.message : 'Unable to load SchoolPay connection status.'
      setError(message)
      notify(message, 'error', 'SchoolPay status unavailable')
    } finally {
      setLoading(false)
    }
  }

  useEffect(() => { void refresh() }, [])

  async function handleConnect(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    setConnecting(true)
    setError('')
    notify('Contacting SchoolPay and validating the supplied credentials.', 'info', 'Connecting to SchoolPay')
    setConnection(current => current ? { ...current, status: 'Connecting', lastError: null } : {
      configured: true, status: 'Connecting', schoolCode, baseUrl: null, lastTestedAt: null, lastSyncAt: null, lastError: null,
    })
    try {
      const result = await connectSchoolPay({ schoolCode: schoolCode.trim(), apiPassword, environment })
      setConnection(result)
      setApiPassword('')
      if (result.status === 'Connected') notify('SchoolPay credentials were saved and the connection test completed.', 'success', 'SchoolPay connected')
      else notify(result.lastError || 'SchoolPay did not confirm a successful connection.', 'warning', 'SchoolPay connection needs attention')
    } catch (err) {
      const message = err instanceof Error ? err.message : 'SchoolPay connection failed.'
      setError(message)
      notify(message, 'error', 'SchoolPay connection failed')
      await refresh()
      setApiPassword('')
    } finally {
      setConnecting(false)
    }
  }

  const connected = connection?.status === 'Connected'

  return (
    <section className="finance-surface schoolpay-connection" aria-label="SchoolPay integration setup">
      <div className="finance-surface-heading">
        <div>
          <span className="eyebrow">PAYMENT PROVIDER CONNECTION</span>
          <h3>SchoolPay integration</h3>
          <p>Connect the school's SchoolPay account to receive payment notifications and synchronize transactions into the finance ledger.</p>
        </div>
        <span className={connected ? 'finance-status success' : connection?.status === 'Connecting' ? 'finance-status pending' : 'finance-status warning'}>
          {loading ? 'Checking' : connection?.status || 'Not configured'}
        </span>
      </div>

      {error && <div className="finance-control-warning" role="alert">{error}</div>}
      {connection?.lastError && <div className="finance-control-warning" role="status">{connection.lastError}</div>}

      <form className="schoolpay-connection-form" onSubmit={handleConnect}>
        <label>
          <span>SchoolPay school code</span>
          <input value={schoolCode} onChange={event => setSchoolCode(event.target.value)} inputMode="numeric" autoComplete="off" required placeholder="Enter the school's numeric code" />
        </label>
        <label>
          <span>SchoolPay transactions API password</span>
          <input type="password" value={apiPassword} onChange={event => setApiPassword(event.target.value)} autoComplete="new-password" required placeholder="Enter API password" />
        </label>
        <label>
          <span>Connection environment</span>
          <select value={environment} onChange={event => setEnvironment(event.target.value as 'production' | 'uat')}>
            <option value="production">Production</option>
            <option value="uat">UAT / Test</option>
          </select>
        </label>
        <div className="schoolpay-connection-actions">
          <button type="submit" className="finance-btn-primary" disabled={connecting || !schoolCode.trim() || !apiPassword}>
            {connecting ? 'Connecting to SchoolPay…' : connected ? 'Save credentials & reconnect' : 'Save credentials & connect'}
          </button>
          <button type="button" className="secondary-button" onClick={() => void refresh()} disabled={loading || connecting}>Refresh status</button>
        </div>
      </form>

      <div className="schoolpay-connection-meta">
        <div><span>School code on record</span><strong>{connection?.schoolCode || 'Not configured'}</strong></div>
        <div><span>Last connection test</span><strong>{formatDate(connection?.lastTestedAt)}</strong></div>
        <div><span>Last successful sync</span><strong>{formatDate(connection?.lastSyncAt)}</strong></div>
      </div>

      <div className="schoolpay-webhook-url">
        <span>Webhook callback endpoint</span>
        <code>{callbackUrl}</code>
        <small>{callbackReady ? 'Register this HTTPS endpoint in the SchoolPay school portal and ask SchoolPay to enable webhook delivery. Transaction Sync remains the recovery mechanism for missed notifications.' : 'Webhook delivery requires a publicly reachable HTTPS backend URL. Configure VITE_API_BASE_URL before registering the callback. Transaction Sync can still recover missed notifications.'}</small>
      </div>
      <p className="finance-muted">The API password is encrypted by the SMIS backend and is never returned to the browser. Connection status changes to Connected only after a successful authenticated request to SchoolPay.</p>
    </section>
  )
}
