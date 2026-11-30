import { useEffect, useState, type FormEvent } from 'react';
import { Link, useNavigate } from 'react-router-dom';
import { useAuth } from '../auth/AuthContext';
import { api, ApiError } from '../api/client';
import { AuthFrame } from '../components/AuthFrame';

export function LoginPage() {
  const { login } = useAuth();
  const navigate = useNavigate();
  const [username, setUsername] = useState('');
  const [password, setPassword] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [submitting, setSubmitting] = useState(false);
  // Off until the server says otherwise: a link to a reset that cannot send mail is worse than none.
  const [canResetByEmail, setCanResetByEmail] = useState(false);

  useEffect(() => {
    api
      .getPasswordResetAvailability()
      .then(({ available }) => setCanResetByEmail(available))
      .catch(() => undefined);
  }, []);

  const onSubmit = async (e: FormEvent) => {
    e.preventDefault();
    setError(null);
    setSubmitting(true);
    try {
      await login(username, password);
      navigate('/');
    } catch (err) {
      setError(err instanceof ApiError ? err.message : 'Login failed.');
    } finally {
      setSubmitting(false);
    }
  };

  return (
    <AuthFrame
      title="Log in"
      footer={
        <>
          No account? <Link to="/register">Register</Link>
        </>
      }
    >
      <form onSubmit={onSubmit}>
        <label>
          Username
          <input
            type="text"
            name="username"
            autoComplete="username"
            spellCheck={false}
            value={username}
            onChange={(e) => setUsername(e.target.value)}
            required
          />
        </label>
        <label>
          Password
          <input
            type="password"
            name="password"
            autoComplete="current-password"
            value={password}
            onChange={(e) => setPassword(e.target.value)}
            required
          />
        </label>
        {error && (
          <p className="error" role="alert">
            {error}
          </p>
        )}
        {canResetByEmail && (
          <p className="hint">
            <Link to="/forgot-password">Forgot password?</Link>
          </p>
        )}
        <button type="submit" disabled={submitting}>
          {submitting ? 'Logging in…' : 'Log in'}
        </button>
      </form>
    </AuthFrame>
  );
}
