<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import Icon from './components/Icon.vue'
import Workspace from './components/Workspace.vue'
import { formatTime } from './services/projection'
import { validCode, validDevice } from './services/remoteApi'
import { useSession } from './services/useSession'
import { useTaskActions } from './services/useTaskActions'

const session = useSession()
const { api, phase, message, signal, snapshot, capabilities, sessionKey, ticket, pair, revoke, sync, denied } = session
const actions = useTaskActions(session)
// Survive drawer changes, session revalidation and reconnects. Only the Host can verify release.
const inputFrozen = ref(false)
const device = ref('')
const code = ref('')
const host = location.host
const canPair = computed(() => phase.value === 'pair' && validDevice(device.value) && validCode(code.value))
function submit() {
  if (!canPair.value) return
  void pair(code.value, device.value)
  code.value = ''
}
watch(phase, next => {
  if (next !== 'pair' && next !== 'exchanging') { device.value = ''; code.value = '' }
})
</script>

<template>
  <Workspace v-if="snapshot" :key="sessionKey" :snapshot="snapshot" :api="api" :signal="signal"
    :input-frozen="inputFrozen" @freeze-input="inputFrozen = true"
    :online="phase === 'connected'" :capabilities="capabilities" :actions="actions" @revoke="revoke" @retry="sync" @denied="denied" />
  <main v-else class="pairing-screen">
    <section class="pairing-card surface" aria-live="polite">
      <header class="brand"><span class="brand-mark">Y</span>Yomori<em>远程</em></header>
      <template v-if="phase === 'insecure'">
        <h1>请使用 HTTPS 地址</h1>
        <p>扫描主控电脑显示的二维码，或在浏览器输入完整的 HTTPS 地址。遇到证书警告时，请回到主控核对证书。</p>
      </template>
      <template v-else-if="phase === 'checking' || phase === 'leaving'">
        <span class="spinner"></span><h1>{{ phase === 'leaving' ? '正在退出此设备' : '正在核对设备授权' }}</h1>
      </template>
      <template v-else-if="phase === 'pair' || phase === 'exchanging'">
        <h1>配对此设备</h1>
        <p>扫码或输入地址后，请在主控电脑的「远程 Web 访问」中生成配对码。配对码两分钟内有效。</p>
        <form data-testid="pair-form" autocomplete="off" @submit.prevent="submit">
          <label for="device-name">设备名称</label>
          <input id="device-name" v-model="device" maxlength="48" required :disabled="phase === 'exchanging'"
            placeholder="输入便于在主控上辨认的名称" />
          <label for="pair-code">六位配对码</label>
          <input id="pair-code" v-model="code" inputmode="numeric" maxlength="6" pattern="[0-9]{6}"
            autocomplete="off" required :disabled="phase === 'exchanging'" placeholder="请输入配对码" />
          <button class="primary-button" type="submit" :disabled="!canPair">
            <Icon name="lock" />{{ phase === 'exchanging' ? '正在请求配对' : '请求配对' }}
          </button>
        </form>
      </template>
      <div v-else-if="phase === 'pending'" data-testid="pending" class="view-stack">
        <h1>等待主控批准</h1>
        <template v-if="ticket">
          <p>请核对主控电脑上的设备名称和以下四位确认码。一致后，在电脑上选择可见通道并批准。</p>
          <strong data-testid="confirmation" class="confirmation">{{ ticket.confirmation }}</strong>
          <p>请求将于本设备时间 {{ formatTime(ticket.expiresAt) }} 过期。批准后本页自动进入工作区。</p>
        </template>
        <p v-else>已找到待批准的申请。刷新后无法再次显示确认码，如未核对请取消并重新配对。</p>
        <button data-testid="revoke" class="secondary-button" type="button" @click="revoke">取消配对</button>
      </div>
      <template v-else-if="phase === 'logout-failed'">
        <h1>退出尚未确认</h1>
        <button class="secondary-button" type="button" @click="revoke">重试退出</button>
      </template>
      <template v-else>
        <h1>暂时无法连接主控</h1>
        <button class="primary-button" type="button" @click="sync"><Icon name="refresh" />重新连接</button>
      </template>
      <p v-if="message" class="pairing-message" role="status">{{ message }}</p>
      <footer v-if="phase !== 'insecure'"><Icon name="shield" :size="16" />{{ host }} · 仅查看</footer>
    </section>
  </main>
</template>
