import { useState, type FormEvent } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import { api, ApiError } from '../api/client';
import { AuthFrame } from '../components/AuthFrame';

/**
 * Where an emailed reset link lands: `/reset-password?user=…&token=…`. Choosing a password here
 * signs the account out everywhere else and retires the link, so it then sends the reader to log in.
 */
export function ResetPasswordPage() {
  const [params] = useSearchParams();
  const userId = params.get('user') ?? '';
  const token = params.get('token') ?? '';

  const [password, setPassword] = useState('');
  const [confirm, setConfirm] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [done, setDone] = useState(false);
  const [submitting, setSubmitting] = useState(false);

  const onSubmit = async (e: FormEvent) => {
    e.preventDefault();
    setError(null);
    if (password !== confirm) {
      setError('The two passwords do not match.');
      return;
    }
    setSubmitting(true);
    try {
      await api.completePasswordReset(userId, token, password);
      setDone(true);
    } catch (err) {
      setError(
        err instanceof ApiError && err.status === 429
          ? 'Too many tries. Wait a few minutes and try again.'
          : err instanceof ApiError
            ? err.message
            : 'Could not reset the password.',
      );
    } finally {
      setSubmitting(false);
    }
  };

  const footer = (
    <>
      Link not working? <Link to="/forgot-password">Ask for a new one</Link>
    </>
  );

  if (!userId || !token) {
    return (
      <AuthFrame title="Reset password" footer={footer}>
        <p className="error" role="alert">
          This link is incomplete. Open it straight from the email, or ask for a new one.
        </p>
      </AuthFrame>
    );
  }

  if (done) {
    return (
      <AuthFrame title="Password reset" footer={<Link to="/login">Log in</Link>}>
        <p className="success" role="status">
          Your new password is saved, and every other device signed in to this account has been
          signed out. Log in with the new password.
        </p>
      </AuthFrame>
    );
  }

  return (
    <AuthFrame title="Choose a new password" footer={footer}>
      <form onSubmit={onSubmit}>
        <label>
          New password
          <input
            type="password"
            name="new-password"
            autoComplete="new-password"
            minLength={8}
            value={password}
            onChange={(e) => setPassword(e.target.value)}
            required
          />
        </label>
        <label>
          Confirm new password
          <input
            type="password"
            autoComplete="new-password"
            minLength={8}
            value={confirm}
            onChange={(e) => setConfirm(e.target.value)}
            required
          />
        </label>
        <p className="hint">At least 8 characters.</p>
        {error && (
          <p className="error" role="alert">
            {error}
          </p>
        )}
        <button type="submit" disabled={submitting}>
          {submitting ? 'Saving…' : 'Save new password'}
        </button>
      </form>
    </AuthFrame>
  );
}
