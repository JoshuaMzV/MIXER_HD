fn main() {
    println!("cargo:rerun-if-changed=src/ffmpeg_shim.c");
    println!("cargo:rerun-if-changed=build.rs");

    cc::Build::new()
        .file("src/ffmpeg_shim.c")
        .include("D:\\Dev\\ffmpeg\\include")
        .compile("ffmpeg_shim");

    println!("cargo:rustc-link-search=native=D:\\Dev\\ffmpeg\\lib");
    println!("cargo:rustc-link-lib=avcodec");
    println!("cargo:rustc-link-lib=avformat");
    println!("cargo:rustc-link-lib=avutil");
}
