import { useState } from 'react';
import { api, ApiError } from '../api/client';

interface RemoveFromLibraryProps {
  workId: number;
  /** Called once the work is gone, since the page it sits on can no longer be opened. */
  onRemoved: () => void;
}

/**
 * Takes a work out of the reader's library for good.
 *
 * Two steps rather than one, because it is not a toggle: the rating, note, favorite, reading
 * place and downloads go with it, and nothing on the page can bring them back.
 */
export function RemoveFromLibrary({ workId, onRemoved }: RemoveFromLibraryProps) {
  const [confirming, setConfirming] = useState(false);
  const [removing, setRemoving] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const remove = async () => {
    setRemoving(true);
    setError(null);
    try {
      await api.removeFromLibrary(workId);
      onRemoved();
    } catch (err) {
      setError(err instanceof ApiError ? err.message : 'Could not remove this work.');
      setRemoving(false);
    }
  };

  return (
    <section className="work-detail-section remove-from-library">
      <h2>Remove from library</h2>

      {confirming ? (
        <>
          <p>
            This removes the work from your library and forgets your status, rating, note, favorite,
            reading place and downloads for it. It won’t come back, even from a ship you follow. To
            add it again later, paste its link on the Favorites page.
          </p>
          <div className="remove-from-library-actions">
            <button type="button" className="danger" disabled={removing} onClick={() => void remove()}>
              {removing ? 'Removing…' : 'Remove it'}
            </button>
            <button type="button" disabled={removing} onClick={() => setConfirming(false)}>
              Keep it
            </button>
          </div>
        </>
      ) : (
        <>
          <p className="hint">
            Takes this work out of your Works, Favorites, Downloads and stats, and keeps it out. Only
            your library changes. Other people’s don’t.
          </p>
          <button type="button" onClick={() => setConfirming(true)}>
            Remove from library…
          </button>
        </>
      )}

      {error && (
        <p className="error" role="alert">
          {error}
        </p>
      )}
    </section>
  );
}
