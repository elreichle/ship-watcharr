/*
 * Whether this browser has entered the reader's PIN, shared by every page that lists works.
 *
 * The lock itself is the server's: while locked it never sends a private favorite, so nothing
 * here hides anything. This only knows the state so pages can offer the right control, and bumps
 * `revision` whenever it changes, so a page showing works reloads them.
 */

import { createContext, useCallback, useContext, useEffect, useRef, useState, type ReactNode } from 'react';
import { api } from '../api/client';
import type { PrivateFavoritesStatus } from '../api/types';

interface PrivateFavoritesValue {
  /** Null until the first answer arrives. */
  status: PrivateFavoritesStatus | null;
  /** Changes every time private favorites appear or disappear. Put it in a loader's dependencies. */
  revision: number;
  /** Adopts a status a request answered with, such as a PIN being set. */
  apply: (next: PrivateFavoritesStatus) => void;
  /** Throws the server's error on a wrong PIN or a lockout. */
  unlock: (pin: string) => Promise<void>;
  lock: () => Promise<void>;
}

const PrivateFavoritesContext = createContext<PrivateFavoritesValue | null>(null);

export function PrivateFavoritesProvider({ children }: { children: ReactNode }) {
  const [status, setStatus] = useState<PrivateFavoritesStatus | null>(null);
  const [revision, setRevision] = useState(0);

  // Whether the last status seen was unlocked, outside state so a change can be noticed without
  // a side effect inside a state updater.
  const wasUnlocked = useRef<boolean | null>(null);

  const apply = useCallback((next: PrivateFavoritesStatus) => {
    if (wasUnlocked.current !== null && wasUnlocked.current !== next.unlocked) setRevision((r) => r + 1);
    wasUnlocked.current = next.unlocked;
    setStatus(next);
  }, []);

  useEffect(() => {
    api.getPrivateFavorites().then(apply).catch(() => {
      // Unknown is treated as locked, which is what the server does too.
    });
  }, [apply]);

  // The unlock runs out on the server on its own. Re-ask when it should have, so the page stops
  // offering "Lock" and reloads into the locked view instead of failing on the next click.
  useEffect(() => {
    if (!status?.unlocked || status.unlockedUntil === null) return;
    const wait = Math.max(0, new Date(status.unlockedUntil).getTime() - Date.now()) + 1000;
    const timer = window.setTimeout(() => {
      api.getPrivateFavorites().then(apply).catch(() => undefined);
    }, wait);
    return () => window.clearTimeout(timer);
  }, [status, apply]);

  const unlock = useCallback(async (pin: string) => {
    apply(await api.unlockPrivateFavorites(pin));
  }, [apply]);

  const lock = useCallback(async () => {
    apply(await api.lockPrivateFavorites());
  }, [apply]);

  return (
    <PrivateFavoritesContext.Provider value={{ status, revision, apply, unlock, lock }}>
      {children}
    </PrivateFavoritesContext.Provider>
  );
}

export function usePrivateFavorites(): PrivateFavoritesValue {
  const value = useContext(PrivateFavoritesContext);
  if (value === null) throw new Error('usePrivateFavorites must be used inside PrivateFavoritesProvider.');
  return value;
}
