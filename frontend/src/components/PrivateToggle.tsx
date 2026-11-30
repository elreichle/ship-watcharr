/*
 * The private mark on a favorite: a padlock beside the heart, open while the favorite is public and
 * shut once it is kept behind the PIN. Shown only on a favorite, and only once a PIN exists.
 */

import { Icon } from './Icon';

interface PrivateToggleProps {
  value: boolean;
  onChange: (value: boolean) => void;
  /** The work's title, for the accessible name. */
  title: string;
}

export function PrivateToggle({ value, onChange, title }: PrivateToggleProps) {
  return (
    <button
      type="button"
      className="favorite-toggle private-toggle"
      aria-pressed={value}
      aria-label={value ? `Make ${title} a public favorite` : `Make ${title} a private favorite`}
      title={value ? 'Private: hidden until your PIN is entered. Click to make public.' : 'Public. Click to hide behind your PIN.'}
      onClick={() => onChange(!value)}
    >
      <Icon name={value ? 'lock' : 'lock-open'} size="s" />
    </button>
  );
}
