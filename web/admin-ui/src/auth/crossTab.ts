/** Tells the other tabs of this origin to clear their data and sign out. The message carries no data. */
export interface SignOutChannel {
  announce(): void;
  listen(onSignOut: () => void): () => void;
}

export const CHANNEL_NAME = 'configuration-admin-ui.session';

export function signOutChannel(): SignOutChannel {
  if (typeof BroadcastChannel === 'undefined') return { announce: () => {}, listen: () => () => {} };
  return {
    announce() {
      const channel = new BroadcastChannel(CHANNEL_NAME);
      channel.postMessage('signed-out');
      channel.close();
    },
    listen(onSignOut) {
      const channel = new BroadcastChannel(CHANNEL_NAME);
      channel.addEventListener('message', (event) => {
        if (event.data === 'signed-out') onSignOut();
      });
      return () => channel.close();
    },
  };
}
