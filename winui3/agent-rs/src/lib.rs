// 供集成测试（黄金样本逐字节比对）与二进制共用的模块入口。
mod window_capture;
#[path = "../../shared/input_commands.rs"]
mod input_commands;
mod window_input;
pub mod desktop;
pub mod gpu_direct_capture;
mod gui_replay;
pub mod integrity;
pub mod log;
pub mod logtail;
pub mod monitor;
pub mod proc;
pub mod proto;
mod recovery;
pub mod runner;
pub mod secret;
pub mod session;
pub mod shot;
pub mod single_instance;
pub mod stats;
pub mod stall;
pub mod task;
pub mod text;
pub mod time;
pub mod wgc_capture;
pub mod winfs;
pub mod wts;
