<script setup lang="ts">
import type { ChannelSnapshot, ScheduleSlot } from '../domain'
import { channelName } from '../services/projection'
import type { TaskActions } from '../services/useTaskActions'
import TaskEntry from './TaskEntry.vue'
import Icon from './Icon.vue'

defineProps<{ slots: ScheduleSlot[]; channels: ChannelSnapshot[]; todayKey?: string; actions: TaskActions }>()
</script>

<template>
  <section class="view-stack" data-testid="today">
    <header class="page-heading"><div>
      <p class="eyebrow"><Icon name="calendar" :size="16" />主机日期 · {{ todayKey || '尚未提供' }}</p>
      <h1>今日安排</h1><p>时段使用主控电脑当地时间。展开通道查看安排顺序。</p>
    </div>
      <button v-if="actions.lastEdit" type="button" class="secondary-button" :disabled="actions.locked" @click="$event.detail < 2 && actions.undo()">
        <Icon name="back" />撤销上一步编排
      </button>
    </header>
    <p v-if="!slots.length" class="empty-state surface">今天没有可见的安排</p>
    <article v-for="slot in slots" :key="slot.id" class="schedule-card surface">
      <header><div>
        <span class="schedule-time">{{ slot.time || '未定时' }}</span>
        <h2>{{ slot.automatic ? '自动执行' : '手动执行' }}</h2>
        <small>{{ slot.id }}</small>
      </div><span class="muted-note">{{ slot.channels.length }} 路通道</span></header>
      <button v-if="slot.channels.length > 1 && actions.canPrepare({ slot: slot.id, channel: null })" type="button"
        class="primary-button slot-start" :disabled="actions.locked" @click="actions.prepare({ slot: slot.id, channel: null })">
        <Icon name="play" />预检启动整个时段
      </button>
      <details v-for="(queue, index) in slot.queues" :key="index" open>
        <summary><Icon name="device" /><span>{{ channelName(queue.channel, channels) }}</span>
          <small>{{ queue.tasks.length }} 项</small><Icon name="chevron" :size="16" />
        </summary>
        <ol><TaskEntry v-for="(name, step) in queue.tasks" :key="step" :label="name" :slot="slot.id" :channel="queue.channel"
          :index="step" :actions="actions" /></ol>
        <p v-if="!queue.tasks.length" class="muted-note">队列内没有可见任务</p>
        <button v-if="queue.tasks.length && actions.canPrepare({ slot: slot.id, channel: queue.channel })" type="button"
          class="secondary-button" :disabled="actions.locked" @click="actions.prepare({ slot: slot.id, channel: queue.channel })">
          <Icon name="play" />预检启动本队列
        </button>
      </details>
      <template v-if="!slot.queues.length">
        <p>{{ slot.channels.map(id => channelName(id, channels)).join('、') }}</p>
        <p class="muted-note">主控未提供每项任务所属的通道，仅显示时段汇总。</p>
        <ol><li v-for="(label, index) in slot.sharedTasks" :key="index">{{ label }}</li></ol>
      </template>
    </article>
  </section>
</template>
