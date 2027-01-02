<script setup lang="ts">
import { computed } from 'vue'
import type { TaskActions } from '../services/useTaskActions'
import { canMove } from '../services/taskPolicy'

const props = defineProps<{ actions: TaskActions; slot: string; channel: string; index: number; label: string }>()
const row = computed(() => props.actions.arrangement(props.slot, props.channel))
const entry = computed(() => row.value?.entries.find(item => item.index === props.index))
</script>

<template>
  <li :class="{ 'editable-entry': entry }">
    <div>{{ index + 1 }}. {{ label }}<small v-if="entry && !entry.enabled"> · 本次已停用</small></div>
    <div v-if="row && entry" class="task-tools" role="group" :aria-label="'第 ' + (index + 1) + ' 项 ' + label">
      <button v-if="canMove(row, entry, index - 1)" type="button" class="text-button" :disabled="actions.locked"
        @click="$event.detail < 2 && actions.move(row, entry, index - 1)">上移</button>
      <button v-if="canMove(row, entry, index + 1)" type="button" class="text-button" :disabled="actions.locked"
        @click="$event.detail < 2 && actions.move(row, entry, index + 1)">下移</button>
      <button v-if="row.toggle" type="button" class="text-button" :disabled="actions.locked"
        @click="$event.detail < 2 && actions.toggle(row, entry)">{{ entry.enabled ? '停用' : '启用' }}</button>
    </div>
  </li>
</template>
