<script setup lang="ts">
import { onMounted, ref } from 'vue'
import type { RemoteSnapshot } from '../domain'
import type { Ticket } from '../services/taskPolicy'
import { channelName, formatTime } from '../services/projection'

const props = defineProps<{ ticket: Ticket; snapshot: RemoteSnapshot; busy: boolean }>()
const emit = defineEmits<{ cancel: []; confirm: [] }>()
const dialog = ref<HTMLDialogElement>()
function displayChannel(id: string) {
  const label = channelName(id, props.snapshot.batches[0].channels)
  return id && label !== id ? label + ' · ' + id : label
}
onMounted(() => dialog.value?.showModal())
</script>

<template>
  <dialog ref="dialog" class="confirm-card task-confirm surface" aria-labelledby="task-heading" @cancel.prevent="emit('cancel')">
    <h2 id="task-heading">{{ ticket.batch ? '停止单个通道' : '核对本次启动队列' }}</h2>
    <p>主控 {{ snapshot.hostName }} · 时段 {{ ticket.slot }}</p>
    <template v-if="ticket.batch && ticket.channel !== null">
      <p>批次 {{ ticket.batch }}</p>
      <strong>{{ displayChannel(ticket.channel) }}</strong>
      <p>仅请求停止上述批次的这个通道，其他通道继续运行。</p>
    </template>
    <template v-else>
      <section v-for="queue in ticket.queues" :key="queue.channel">
        <strong>{{ displayChannel(queue.channel) }}</strong>
        <ol>
          <li v-for="(step, index) in queue.steps" :key="index">
            {{ step.taskId ? snapshot.taskNames?.get(step.taskId) || step.taskId
              : (step.beforeConnect ? '连接前等待 ' : '等待 ') + step.waitSeconds + ' 秒' }}
          </li>
        </ol>
      </section>
      <p>按以上顺序执行，结束后保留会话。</p>
    </template>
    <small>请在本设备时间 {{ formatTime(ticket.expiresAt) }} 前确认。</small>
    <div class="modal-actions">
      <button class="secondary-button" type="button" autofocus @click="emit('cancel')">取消</button>
      <button class="primary-button" :class="{ danger: ticket.batch }" type="button" :disabled="busy" @click="$event.detail < 2 && emit('confirm')">
        {{ ticket.batch ? '确认停止本通道' : '确认启动' }}
      </button>
    </div>
  </dialog>
</template>
