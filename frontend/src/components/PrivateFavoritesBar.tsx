/*
 * The lock on the Favorites page: a PIN box while private favorites are hidden, a Lock button
 * while they are shown, and a pointer to Settings before any PIN exists.
 */

import { useState, type FormEvent } from 'react';
import { Link } from 'react-router-dom';
import { ApiError } from '../api/client';
import { formatDateTime } from '../format';
import { Icon } from './Icon';
import { usePrivateFavorites } from './PrivateFavoritesProvider';

export function PrivateFavoritesBar() {
  const { status, unlock, lock } = usePrivateFavorites();
  const [pin, setPin] = useState('');
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  if (status === null) return null;

  if (!status.hasPin) {
    return (
      <p className="hint private-favorites-bar">
        Want some favorites kept out of sight? <Link to="/settings/account">Set a PIN</Link>, then
        use the padlock beside a favorite’s heart to make it private.
      </p>
    );
  }

  const onUnlock = async (e: FormEvent) => {
    e.preventDefault();
    setError(null);
    setBusy(true);
    try {
      await unlock(pin);
      setPin('');
    } catch (err) {
      setError(err instanceof ApiError ? err.message : 'Could not check that PIN.');
    } finally {
      setBusy(false);
    }
  };

  const onLock = async () => {
    setError(null);
    setBusy(true);
    try {
      await lock();
    } catch (err) {
      setError(err instanceof ApiError ? err.message : 'Could not lock.');
    } finally {
      setBusy(false);
    }
  };

  if (status.unlocked) {
    const count = status.privateCount ?? 0;
    return (
      <div className="private-favorites-bar">
        <Icon name="lock-open" size="s" />
        <span>
          Showing {count} private favorite{count === 1 ? '' : 's'}
          {status.unlockedUntil && <> until {formatDateTime(status.unlockedUntil)}</>}.
        </span>
        <button type="button" disabled={busy} onClick={onLock}>
          Lock
        </button>
        {error && (
          <p className="error" role="alert">
            {error}
          </p>
        )}
      </div>
    );
  }

  return (
    <form className="private-favorites-bar" onSubmit={onUnlock}>
      <Icon name="lock" size="s" />
      <label>
        <span className="visually-hidden">PIN</span>
        <input
          type="password"
          inputMode="numeric"
          autoComplete="off"
          pattern="[0-9]*"
          maxLength={12}
          placeholder="PIN"
          aria-label="PIN for private favorites"
          value={pin}
          onChange={(e) => setPin(e.target.value.replace(/\D/g, ''))}
        />
      </label>
      <button type="submit" disabled={busy || pin.length < 4}>
        {busy ? 'Checking…' : 'Show private favorites'}
      </button>
      {status.lockedOutUntil && !error && (
        <p className="error" role="alert">
          Too many wrong PINs. Try again after {formatDateTime(status.lockedOutUntil)}.
        </p>
      )}
      {error && (
        <p className="error" role="alert">
          {error}
        </p>
      )}
    </form>
  );
}
