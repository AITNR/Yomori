import { defineConfig, loadEnv } from 'vite'
import vue from '@vitejs/plugin-vue'

export default defineConfig(({ command, mode }) => ({
  plugins: [vue()],
  define: {
    __REMOTE_DEMO__: command === 'serve' && mode === 'development'
      && loadEnv(mode, process.cwd()).VITE_REMOTE_DEMO === 'true',
  },
  build: { sourcemap: false },
}))
