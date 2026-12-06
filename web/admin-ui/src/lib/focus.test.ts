import { afterEach, describe, expect, it, vi } from 'vitest';
import { takeFocusFrom } from './focus';

/**
 * A "toast button" holds the focus; when it loses it, it gives it to the "field" (as the toasts do). What a browser
 * then does with the first move to the target is played by replacing the target's focus().
 */
function page() {
  document.body.innerHTML = '<input id="field"><button id="toast">View</button><button id="target">Keep editing</button>';
  const [field, toast, target] = ['field', 'toast', 'target'].map((id) => document.getElementById(id)!);
  const move = target.focus.bind(target);
  return { field, toast, target, move };
}

describe('takeFocusFrom', () => {
  afterEach(() => {
    vi.restoreAllMocks();
    document.body.replaceChildren();
  });

  it('returns to the element that had the focus', () => {
    const { toast, target } = page();
    toast.focus();
    expect(takeFocusFrom(target)).toBe(toast);
    expect(document.activeElement).toBe(target);
  });

  it('returns to the element that answered, when that cancelled the first move', () => {
    const { field, toast, target, move } = page();
    toast.focus();
    let calls = 0;
    target.focus = () => (calls++ === 0 ? field.focus() : move());
    expect(takeFocusFrom(target)).toBe(field);
    expect(document.activeElement).toBe(target);
  });

  it('returns to the element that answered, when the first move is completed anyway', () => {
    const { field, toast, target, move } = page();
    toast.focus();
    target.focus = () => {
      field.focus();
      move();
    };
    expect(takeFocusFrom(target)).toBe(field);
    expect(document.activeElement).toBe(target);
  });

  it('has nothing to move without a target', () => {
    const { toast } = page();
    toast.focus();
    expect(takeFocusFrom(null)).toBe(toast);
  });

  for (const fails of [false, true]) {
    it(`stops watching afterwards${fails ? ', also when the focus cannot be moved' : ''}`, () => {
      const { toast, target } = page();
      toast.focus();
      if (fails)
        target.focus = () => {
          throw new Error('refused');
        };
      const added = vi.spyOn(document, 'addEventListener');
      const removed = vi.spyOn(document, 'removeEventListener');
      let refused = false;
      try {
        takeFocusFrom(target);
      } catch {
        refused = true;
      }
      expect(refused).toBe(fails);
      const watching = added.mock.calls.filter(([type]) => type === 'focusin');
      expect(watching).toHaveLength(1);
      expect(removed.mock.calls.filter(([type]) => type === 'focusin')).toEqual(watching);
    });
  }
});
