import { createApp } from 'vue'
import App from './App.vue'
import './styles.css'

if (__REMOTE_DEMO__) {
  void import('./DemoApp.vue').then(({ default: demo }) => createApp(demo).mount('#app'))
} else {
  createApp(App).mount('#app')
}
