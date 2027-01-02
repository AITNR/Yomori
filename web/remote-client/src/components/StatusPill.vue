<script setup lang="ts">
import type { ChannelStatus } from '../domain'
import Icon from './Icon.vue'

const props = defineProps<{ status: ChannelStatus | 'online' | 'pending' }>()
const labels: Record<typeof props.status, string> = { running: '运行中', done: '已完成', failed: '异常', stopped: '已停止', online: '在线', offline: '离线', unknown: '未知', pending: '待核实' }
const icon: Record<typeof props.status, string> = { running: 'clock', done: 'check', failed: 'alert', stopped: 'stop', online: 'wifi', offline: 'offline', unknown: 'info', pending: 'clock' }
</script>

<template>
  <span class="status-pill" :class="'status-' + props.status"><Icon :name="icon[props.status]" :size="13" />{{ labels[props.status] }}</span>
</template>
