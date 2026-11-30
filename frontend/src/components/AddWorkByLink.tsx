import { useCallback, useEffect, useRef, useState } from 'react';
import { api, ApiError } from '../api/client';
import type { AddedWork } from '../api/types';

/** How often the list is re-read while a link is on its way in. */
const POLL_MS = 5000;

interface AddWorkByLinkProps {
  /** Called whenever a work has made it into the favorites, so the list under this can reload. */
  onAdded: () => void;
}

/**
 * Adds a work to the favorites by its AO3 link, whatever ships the reader follows.
 *
 * The server answers straight away and reads the work's page in the background — requests to AO3
 * are spaced out on purpose — so a pasted link shows here as pending until it lands. A request
 * that disappears from the server's list made it in; one that failed stays, saying why, until the
 * reader dismisses it.
 */
export function AddWorkByLink({ onAdded }: AddWorkByLinkProps) {
  const [url, setUrl] = useState('');
  const [submitting, setSubmitting] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [message, setMessage] = useState<string | null>(null);
  const [requests, setRequests] = useState<AddedWork[]>([]);

  // The pending ids the last read saw, so the next read can tell which of them have since landed.
  const pendingIds = useRef<Set<number>>(new Set());

  const refresh = useCallback(async () => {
    let next: AddedWork[];
    try {
      next = await api.getAddedWorks();
    } catch {
      // A missed poll is not worth a banner: the next one, or a reload, will catch up.
      return;
    }

    const stillPending = new Set(next.filter((r) => r.status === 'Pending').map((r) => r.id));
    const failed = new Set(next.filter((r) => r.status === 'Failed').map((r) => r.id));
    const landed = [...pendingIds.current].filter((id) => !stillPending.has(id) && !failed.has(id));

    pendingIds.current = stillPending;
    setRequests(next);

    if (landed.length > 0) {
      setMessage(
        landed.length === 1
          ? 'A work you added is now in your favorites, and its EPUB is on its way to Downloads.'
          : `${landed.length} works you added are now in your favorites, and their EPUBs are on their way to Downloads.`,
      );
      onAdded();
    }
  }, [onAdded]);

  useEffect(() => {
    void refresh();
  }, [refresh]);

  const anyPending = requests.some((r) => r.status === 'Pending');

  useEffect(() => {
    if (!anyPending) return;
    const timer = window.setInterval(() => void refresh(), POLL_MS);
    return () => window.clearInterval(timer);
  }, [anyPending, refresh]);

  const onSubmit = async (e: React.FormEvent) => {
    e.preventDefault();
    setSubmitting(true);
    setError(null);
    setMessage(null);

    try {
      const added = await api.addWorkByLink(url.trim());
      setUrl('');

      if (added.status === 'Added') {
        setMessage(
          `Added “${added.title ?? `work ${added.workId}`}” to your favorites. Its EPUB is on its way to Downloads.`,
        );
        onAdded();
      } else {
        pendingIds.current.add(added.id);
        await refresh();
      }
    } catch (err) {
      setError(err instanceof ApiError ? err.message : 'Could not add that work.');
    } finally {
      setSubmitting(false);
    }
  };

  const remove = async (id: number) => {
    try {
      await api.deleteAddedWork(id);
      pendingIds.current.delete(id);
      setRequests((current) => current.filter((r) => r.id !== id));
    } catch (err) {
      setError(err instanceof ApiError ? err.message : 'Could not remove that request.');
    }
  };

  return (
    <section className="add-work-by-link">
      <form className="inline-form" onSubmit={(e) => void onSubmit(e)}>
        <label className="ship-tag-field">
          Add a work by its AO3 link
          <input
            name="url"
            type="text"
            inputMode="url"
            autoComplete="off"
            spellCheck={false}
            value={url}
            onChange={(e) => setUrl(e.target.value)}
            placeholder="https://archiveofourown.org/works/12345"
            maxLength={500}
          />
        </label>
        <button type="submit" disabled={submitting || url.trim() === ''}>
          {submitting ? 'Adding…' : 'Add'}
        </button>
      </form>

      <p className="hint">
        Works from any ship, followed or not. The work is fetched from AO3 a moment later, added to
        your favorites, and its EPUB downloaded.
      </p>

      {error && (
        <p className="error" role="alert">
          {error}
        </p>
      )}
      {message && <p role="status">{message}</p>}

      {requests.length > 0 && (
        <ul className="added-work-requests">
          {requests.map((r) => (
            <li key={r.id}>
              <a href={`https://archiveofourown.org/works/${r.workId}`} target="_blank" rel="noreferrer">
                Work {r.workId}
              </a>{' '}
              {r.status === 'Pending' ? (
                <span className="hint">
                  {r.lastError ? `Waiting to try again: ${r.lastError}` : 'Fetching from AO3…'}
                </span>
              ) : (
                <span className="error">{r.lastError ?? 'Could not be added.'}</span>
              )}{' '}
              <button type="button" className="link" onClick={() => void remove(r.id)}>
                {r.status === 'Pending' ? 'Cancel' : 'Dismiss'}
              </button>
            </li>
          ))}
        </ul>
      )}
    </section>
  );
}
