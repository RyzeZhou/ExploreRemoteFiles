//! erfproto-wire：ERF-Proto 线格式与握手协商。
//! 规范见 docs/ERF_PROTOCOL_M0_DRAFT.md。类型码/状态码/能力位中性命名，保留值见草案。
pub mod action;
pub mod flow;
pub mod frame;
pub mod hello;
pub mod session;

pub use action::*;
pub use flow::*;
pub use frame::*;
pub use hello::*;
pub use session::*;