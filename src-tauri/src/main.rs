#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

fn main() {
    // Velopack must process install/update lifecycle arguments before Tauri starts.
    velopack::VelopackApp::build().run();
    pulseplayer_lib::run();
}
