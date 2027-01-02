import { createRequire } from 'node:module'
import { resolve } from 'node:path'
import { pathToFileURL } from 'node:url'

// Resolve the same Vite, Vue compiler and runtime already installed for the client.
const root = resolve(import.meta.dirname, '../../../web/remote-client')
const client = createRequire(resolve(root, 'package.json'))
const load = name => import(pathToFileURL(client.resolve(name)))
const { build } = await load('vite')
const { default: vue } = await load('@vitejs/plugin-vue')
await build({
  root, configFile: false, envDir: false, publicDir: false, plugins: [vue()],
  define: { 'process.env.NODE_ENV': '"production"' },
  resolve: { dedupe: ['vue'] },
  build: {
    outDir: process.argv[2], emptyOutDir: false,
    lib: { entry: resolve(import.meta.dirname, 'mount.mjs'), formats: ['iife'], name: 'Fixture', fileName: () => 'app.js', cssFileName: 'app' },
  },
})
