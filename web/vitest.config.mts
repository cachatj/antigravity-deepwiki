import { defineConfig } from 'vitest/config'
import react from '@vitejs/plugin-react'
import path from 'path'

const [nodeMajor, nodeMinor] = process.versions.node.split('.').map(Number)
const needsRequireModuleFlag = nodeMajor === 20 && nodeMinor < 19

export default defineConfig({
  plugins: [react()],
  test: {
    environment: 'jsdom',
    globals: true,
    setupFiles: ['./vitest.setup.ts'],
    include: ['**/*.{test,spec}.{js,mjs,cjs,ts,mts,cts,jsx,tsx}'],
    ...(needsRequireModuleFlag ? { execArgv: ['--experimental-require-module'] } : {}),
  },
  resolve: {
    alias: {
      '@': path.resolve(__dirname, './'),
    },
  },
})
