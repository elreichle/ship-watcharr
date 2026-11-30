import { useState, type FormEvent } from 'react';
import { Link } from 'react-router-dom';
import { api, ApiError } from '../api/client';
import { AuthFrame } from '../components/AuthFrame';

/**
 * Asks for a reset link. Only linked from the sign-in page when System → Email is set up; reached
 * any other way, the server answers that this instance cannot send email, and that is shown.
 */
export function ForgotPasswordPage() {
  const [usernameOrEmail, setUsernameOrEmail] = useState('');
  const [sent, setSent] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [submitting, setSubmitting] = useState(false);

  const onSubmit = async (e: FormEvent) => {
    e.preventDefault();
    setError(null);
    setSubmitting(true);
    try {
      const { message } = await api.requestPasswordReset(usernameOrEmail.trim());
      setSent(message);
    } catch (err) {
      setError(
        err instanceof ApiError && err.status === 429
          ? 'Too many tries. Wait a few minutes and try again.'
          : err instanceof ApiError
            ? err.message
            : 'Could not ask for a reset link.',
      );
    } finally {
      setSubmitting(false);
    }
  };

  return (
    <AuthFrame
      title="Reset password"
      footer={
        <>
          Remembered it? <Link to="/login">Log in</Link>
        </>
      }
    >
      {sent ? (
        <p className="success" role="status">
          {sent} If nothing arrives, check your spam folder, or ask whoever runs this instance.
        </p>
      ) : (
        <form onSubmit={onSubmit}>
          <p className="hint">
            Enter your username, or the email address saved under Settings → Account. A link to
            choose a new password will be emailed to that address.
          </p>
          <label>
            Username or email
            <input
              type="text"
              name="username"
              autoComplete="username"
              spellCheck={false}
              value={usernameOrEmail}
              onChange={(e) => setUsernameOrEmail(e.target.value)}
              required
            />
          </label>
          {error && (
            <p className="error" role="alert">
              {error}
            </p>
          )}
          <button type="submit" disabled={submitting}>
            {submitting ? 'Sending…' : 'Email me a link'}
          </button>
        </form>
      )}
    </AuthFrame>
  );
}
