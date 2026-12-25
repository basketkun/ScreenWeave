//! ScreenWeave engine shared by the three native front ends.
mod agent_port;
#[cfg(not(target_os = "android"))]
mod agent_setup;
mod assistant;
mod bluetooth;
pub mod geometry;
pub mod security;

pub mod clip;
pub mod events;
mod guest;
pub mod model;

pub mod input;
pub mod network;
mod pairing;
mod profiles;
pub mod state;
pub mod transfer;
mod updates;

pub mod engine;
pub mod ffi;
pub use engine::Engine;

#[cfg(feature = "idle-fixture")]
mod idle_fixture;
