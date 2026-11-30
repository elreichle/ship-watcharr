import { useEffect, useState, type FormEvent } from 'react';
import { api, ApiError } from '../api/client';
import type { EmailSettings } from '../api/types';
import { SkeletonRows } from '../components/Skeleton';
import { formatDateTime } from '../format';

/**
 * System → Email: the mail account password reset links are sent from. Saving it is what puts
 * "Forgot password?" on the sign-in page; removing it takes the link away again.
 */
export function EmailSettingsPage() {
  const [settings, setSettings] = useState<EmailSettings | null>(null);
  const [loadError, setLoadError] = useState<string | null>(null);

  const [smtpHost, setSmtpHost] = useState('smtp.gmail.com');
  const [smtpPort, setSmtpPort] = useState('587');
  const [smtpUsername, setSmtpUsername] = useState('');
  const [smtpPassword, setSmtpPassword] = useState('');
  const [fromAddress, setFromAddress] = useState('');
  // The address this page is open at is almost always the one to use, so it starts there. It is
  // still saved rather than read per request — see EmailSettings.SiteAddress on the server.
  const [siteAddress, setSiteAddress] = useState(window.location.origin);

  const [saving, setSaving] = useState(false);
  const [saveError, setSaveError] = useState<string | null>(null);
  const [saveMessage, setSaveMessage] = useState<string | null>(null);

  const [testTo, setTestTo] = useState('');
  const [testing, setTesting] = useState(false);
  const [testError, setTestError] = useState<string | null>(null);
  const [testMessage, setTestMessage] = useState<string | null>(null);

  const apply = (next: EmailSettings) => {
    setSettings(next);
    if (next.isConfigured) {
      setSmtpHost(next.smtpHost ?? '');
      setSmtpPort(String(next.smtpPort ?? ''));
      setSmtpUsername(next.smtpUsername ?? '');
      setFromAddress(next.fromAddress ?? '');
      setSiteAddress(next.siteAddress ?? '');
    }
    setSmtpPassword('');
  };

  const load = () => {
    setLoadError(null);
    api
      .getEmailSettings()
      .then(apply)
      .catch(() => setLoadError('Failed to load the email settings.'));
  };

  useEffect(load, []);

  const onSave = async (e: FormEvent) => {
    e.preventDefault();
    setSaveError(null);
    setSaveMessage(null);
    setTestMessage(null);
    setTestError(null);
    setSaving(true);
    try {
      apply(
        await api.saveEmailSettings({
          smtpHost: smtpHost.trim(),
          smtpPort: Number(smtpPort),
          smtpUsername: smtpUsername.trim(),
          smtpPassword,
          fromAddress: fromAddress.trim(),
          siteAddress: siteAddress.trim(),
        }),
      );
      setSaveMessage('Saved. Send a test below to check it works.');
    } catch (err) {
      setSaveError(err instanceof ApiError ? err.message : 'Failed to save the email settings.');
    } finally {
      setSaving(false);
    }
  };

  const onRemove = async () => {
    setSaveError(null);
    setSaveMessage(null);
    setSaving(true);
    try {
      const next = await api.removeEmailSettings();
      apply(next);
      setSmtpUsername('');
      setFromAddress('');
      setSaveMessage('Removed. The sign-in page no longer offers "Forgot password?".');
    } catch (err) {
      setSaveError(err instanceof ApiError ? err.message : 'Failed to remove the email settings.');
    } finally {
      setSaving(false);
    }
  };

  const onTest = async (e: FormEvent) => {
    e.preventDefault();
    setTestError(null);
    setTestMessage(null);
    setTesting(true);
    try {
      setTestMessage((await api.sendTestEmail(testTo)).message);
    } catch (err) {
      setTestError(err instanceof ApiError ? err.message : 'Failed to send the test email.');
    } finally {
      setTesting(false);
    }
  };

  return (
    <div className="page">
      <h1>Email</h1>

      <p className="hint">
        The mail account this instance sends password reset links from. Once it is saved, the
        sign-in page offers “Forgot password?” to anyone with an email address under Settings →
        Account. Without it, a forgotten password is reset on the server with the{' '}
        <code>reset-password</code> command.
      </p>

      <section>
        <h2>Status</h2>
        {loadError !== null ? (
          <p className="error" role="alert">
            {loadError}{' '}
            <button type="button" className="link" onClick={load}>
              Try again
            </button>
          </p>
        ) : settings === null ? (
          <SkeletonRows rows={2} kind="line" />
        ) : settings.isConfigured ? (
          <table className="identity-table">
            <tbody>
              <tr>
                <th>Sending as</th>
                <td>
                  <code>{settings.fromAddress || settings.smtpUsername}</code> through{' '}
                  <code>
                    {settings.smtpHost}:{settings.smtpPort}
                  </code>
                </td>
              </tr>
              <tr>
                <th>Links point to</th>
                <td>
                  <code>{settings.siteAddress}</code>
                </td>
              </tr>
              {settings.updatedAt && (
                <tr>
                  <th>Saved</th>
                  <td>{formatDateTime(settings.updatedAt)}</td>
                </tr>
              )}
            </tbody>
          </table>
        ) : (
          <p className="hint">Not set up. Password reset by email is off.</p>
        )}
      </section>

      <section>
        <h2>Mail account</h2>
        <p className="hint">
          For Gmail: turn on 2-Step Verification for the Google account, then create an app password
          at myaccount.google.com → Security → App passwords, and paste it below. Your normal Gmail
          password will not work here. The app password is stored encrypted and is never shown
          again.
        </p>

        <form onSubmit={(e) => void onSave(e)}>
          <label>
            SMTP server
            <input
              value={smtpHost}
              onChange={(e) => setSmtpHost(e.target.value)}
              autoComplete="off"
              spellCheck={false}
              required
            />
          </label>
          <label>
            Port
            <input
              type="number"
              inputMode="numeric"
              min={1}
              max={65535}
              value={smtpPort}
              onChange={(e) => setSmtpPort(e.target.value)}
              required
            />
          </label>
          <p className="hint">587 for Gmail. 465 also works. Either way the connection is encrypted.</p>
          <label>
            Username
            <input
              value={smtpUsername}
              onChange={(e) => setSmtpUsername(e.target.value)}
              placeholder="you@gmail.com"
              autoComplete="off"
              spellCheck={false}
              required
            />
          </label>
          <label>
            {settings?.isConfigured ? 'New app password' : 'App password'}
            <input
              type="password"
              value={smtpPassword}
              onChange={(e) => setSmtpPassword(e.target.value)}
              placeholder={settings?.isConfigured ? 'saved — leave blank to keep it' : ''}
              autoComplete="new-password"
              required={!settings?.isConfigured}
            />
          </label>
          <label>
            From address (optional)
            <input
              type="email"
              value={fromAddress}
              onChange={(e) => setFromAddress(e.target.value)}
              placeholder="same as the username"
              autoComplete="off"
              spellCheck={false}
            />
          </label>
          <label>
            Site address
            <input
              type="url"
              value={siteAddress}
              onChange={(e) => setSiteAddress(e.target.value)}
              placeholder="https://ships.example.com"
              autoComplete="off"
              spellCheck={false}
              required
            />
          </label>
          <p className="hint">
            Where the link in the email takes people. It has to be an address they can open from
            wherever they read their email: a home-network address like http://192.168.1.50:8080 only
            works at home.
          </p>

          {saveError && (
            <p className="error" role="alert">
              {saveError}
            </p>
          )}
          {saveMessage && (
            <p className="success" role="status">
              {saveMessage}
            </p>
          )}

          <div className="button-row">
            <button type="submit" disabled={saving}>
              {saving ? 'Saving…' : 'Save'}
            </button>
            {settings?.isConfigured && (
              <button type="button" disabled={saving} onClick={() => void onRemove()}>
                Remove
              </button>
            )}
          </div>
        </form>
      </section>

      {settings?.isConfigured && (
        <section>
          <h2>Send a test</h2>
          <form onSubmit={(e) => void onTest(e)}>
            <label>
              Send to
              <input
                type="email"
                value={testTo}
                onChange={(e) => setTestTo(e.target.value)}
                placeholder="your account email"
                autoComplete="email"
                spellCheck={false}
              />
            </label>
            {testError && (
              <p className="error" role="alert">
                {testError}
              </p>
            )}
            {testMessage && (
              <p className="success" role="status">
                {testMessage}
              </p>
            )}
            <button type="submit" disabled={testing}>
              {testing ? 'Sending…' : 'Send test email'}
            </button>
          </form>
        </section>
      )}
    </div>
  );
}
