import { createStore } from 'solid-js';

export interface DropOverlayController {
  show(): void;
  hide(): void;
}

export interface DropOverlayState {
  visible: boolean;
}

const [state, setState] = createStore<DropOverlayState>({
  visible: false,
});

export const dropOverlayState = state;

export const dropOverlayController: DropOverlayController = {
  show() {
    setState((draft) => {
      draft.visible = true;
    });
  },

  hide() {
    setState((draft) => {
      draft.visible = false;
    });
  },
};
