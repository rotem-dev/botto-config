import type { Config } from 'tailwindcss';

/** Colors are the semantic CSS variables of src/styles/tokens.css only; there is no raw palette. */
const token = (name: string) => `rgb(var(--color-${name}) / <alpha-value>)`;

export default {
  darkMode: 'class',
  content: ['./index.html', './src/**/*.{ts,tsx}'],
  theme: {
    colors: {
      transparent: 'transparent',
      current: 'currentColor',
      canvas: token('canvas'),
      surface: token('surface'),
      'surface-muted': token('surface-muted'),
      content: token('text'),
      muted: token('text-muted'),
      line: token('border'),
      control: token('border-control'),
      accent: token('accent'),
      'on-accent': token('on-accent'),
      link: token('link'),
      focus: token('focus'),
      overlay: token('overlay'),
      danger: token('danger'),
      'danger-surface': token('danger-surface'),
      warning: token('warning'),
      'warning-surface': token('warning-surface'),
      success: token('success'),
      'success-surface': token('success-surface'),
      'scope-pair': token('scope-pair'),
      'scope-tenant': token('scope-tenant'),
      'scope-application': token('scope-application'),
      'scope-global': token('scope-global'),
      'env-development': token('env-development'),
      'on-env-development': token('on-env-development'),
      'env-test': token('env-test'),
      'on-env-test': token('on-env-test'),
      'env-production': token('env-production'),
      'on-env-production': token('on-env-production'),
    },
    extend: {
      fontFamily: {
        sans: ['system-ui', '-apple-system', 'Segoe UI', 'Roboto', 'sans-serif'],
        mono: ['ui-monospace', 'SFMono-Regular', 'Cascadia Mono', 'Consolas', 'monospace'],
      },
    },
  },
  plugins: [],
} satisfies Config;
