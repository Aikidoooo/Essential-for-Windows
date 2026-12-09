//! Essential GPU協調圧縮・展開 CLI (`essential-gzip`)。
//!
//! サブコマンド:
//! - pack INPUT -o OUTPUT [--format cga|zip] [--backend auto|cpu|gpu]
//! - unpack INPUT -o OUTPUT [--backend auto|cpu|gpu]
//! - inspect INPUT
//! - verify INPUT [--backend auto|cpu|gpu]

use std::path::PathBuf;
use std::process;

use essential_core::gzip_engine::{
    ArchiveFormat, BackendMode, EncodeOptions, GzipLimits, InspectReport, UnpackSecurityOptions,
    benchmark_sample, inspect_path, pack_path, probe_gpu_info, unpack_paths_with_options,
    verify_path_with_password,
};

fn print_usage() {
    eprintln!(
        "使用方法:
  essential-gzip pack INPUT -o OUTPUT [--format cga|zip] [--backend auto|cpu|gpu] [--password PASS]
  essential-gzip unpack INPUT -o OUTPUT [--backend auto|cpu|gpu] [--password PASS] [--no-scan] [--no-motw]
  essential-gzip inspect INPUT
  essential-gzip verify INPUT [--backend auto|cpu|gpu] [--password PASS]
  essential-gzip gpu-info
  essential-gzip bench [MIB]"
    );
}

fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();
    if args.is_empty() {
        print_usage();
        process::exit(2);
    }

    let cmd = args[0].as_str();
    let res: Result<(), String> = match cmd {
        "pack" => run_pack(&args[1..]),
        "unpack" => run_unpack(&args[1..]),
        "inspect" => run_inspect(&args[1..]),
        "verify" => run_verify(&args[1..]),
        "gpu-info" => {
            let info = probe_gpu_info();
            println!("{}", serde_json::to_string_pretty(&info).unwrap_or_default());
            Ok(())
        }
        "bench" => {
            let mib = args
                .get(1)
                .and_then(|s| s.parse::<usize>().ok())
                .unwrap_or(4);
            benchmark_sample(mib)
                .map(|b| println!("{}", serde_json::to_string_pretty(&b).unwrap_or_default()))
                .map_err(|e| e.to_string())
        }
        _ => {
            print_usage();
            Err(format!("未知のコマンドです: {cmd}"))
        }
    };

    if let Err(err) = res {
        eprintln!("エラー: {err}");
        process::exit(1);
    }
}

fn run_pack(args: &[String]) -> Result<(), String> {
    let mut input: Option<PathBuf> = None;
    let mut output: Option<PathBuf> = None;
    let mut format = ArchiveFormat::Cga;
    let mut format_explicit = false;
    let mut backend = BackendMode::Auto;
    let mut password: Option<String> = None;

    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "-o" | "--output" => {
                i += 1;
                let v = args.get(i).ok_or("-o の後にパスが必要です")?;
                output = Some(PathBuf::from(v));
            }
            "--format" => {
                i += 1;
                let v = args.get(i).ok_or("--format の後に形式が必要です")?;
                format = ArchiveFormat::parse(v).map_err(|e| e.to_string())?;
                format_explicit = true;
            }
            "--backend" => {
                i += 1;
                let v = args.get(i).ok_or("--backend の後に値が必要です")?;
                backend = BackendMode::parse(v).map_err(|e| e.to_string())?;
            }
            "-p" | "--password" => {
                i += 1;
                let v = args.get(i).ok_or("--password の後にパスワードが必要です")?;
                password = Some(v.clone());
            }
            v if !v.starts_with('-') && input.is_none() => {
                input = Some(PathBuf::from(v));
            }
            other => return Err(format!("不正な引数です: {other}")),
        }
        i += 1;
    }

    let in_path = input.ok_or("INPUT パスを指定してください")?;
    let out_path = output.ok_or("-o OUTPUT パスを指定してください")?;
    if !format_explicit && password.as_deref().is_some_and(|p| !p.is_empty()) {
        format = ArchiveFormat::Zip;
    }
    let opts = EncodeOptions {
        backend,
        password,
        ..Default::default()
    };

    let stats = pack_path(&in_path, &out_path, format, &opts, None, |_| {})
        .map_err(|e| e.to_string())?;
    println!("{}", serde_json::to_string_pretty(&stats).unwrap_or_default());
    Ok(())
}

fn run_unpack(args: &[String]) -> Result<(), String> {
    let mut input: Option<PathBuf> = None;
    let mut output: Option<PathBuf> = None;
    let mut backend = BackendMode::Auto;
    let mut security = UnpackSecurityOptions::default();

    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "-o" | "--output" => {
                i += 1;
                let v = args.get(i).ok_or("-o の後にパスが必要です")?;
                output = Some(PathBuf::from(v));
            }
            "--backend" => {
                i += 1;
                let v = args.get(i).ok_or("--backend の後に値が必要です")?;
                backend = BackendMode::parse(v).map_err(|e| e.to_string())?;
            }
            "-p" | "--password" => {
                i += 1;
                let v = args.get(i).ok_or("--password の後にパスワードが必要です")?;
                security.password = Some(v.clone());
            }
            "--no-scan" => {
                security.scan_malware = false;
            }
            "--no-motw" => {
                security.inherit_motw = false;
            }
            v if !v.starts_with('-') && input.is_none() => {
                input = Some(PathBuf::from(v));
            }
            other => return Err(format!("不正な引数です: {other}")),
        }
        i += 1;
    }

    let in_path = input.ok_or("INPUT パスを指定してください")?;
    let out_path = output.ok_or("-o OUTPUT パスを指定してください")?;
    let stats = unpack_paths_with_options(
        &[in_path],
        &out_path,
        backend,
        GzipLimits::default(),
        &security,
        None,
        |_| {},
    )
    .map_err(|e| e.to_string())?;
    println!("{}", serde_json::to_string_pretty(&stats).unwrap_or_default());
    Ok(())
}

fn run_inspect(args: &[String]) -> Result<(), String> {
    let in_path = args
        .iter()
        .find(|s| !s.starts_with('-'))
        .map(PathBuf::from)
        .ok_or("INPUT パスを指定してください")?;

    let rep = inspect_path(&in_path, GzipLimits::default()).map_err(|e| e.to_string())?;
    match rep {
        InspectReport::Cga(s) => println!("{}", serde_json::to_string_pretty(&s).unwrap_or_default()),
        InspectReport::Zip(s) => println!("{}", serde_json::to_string_pretty(&s).unwrap_or_default()),
    }
    Ok(())
}

fn run_verify(args: &[String]) -> Result<(), String> {
    let mut input: Option<PathBuf> = None;
    let mut backend = BackendMode::Auto;
    let mut password: Option<String> = None;
    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "--backend" => {
                i += 1;
                let v = args.get(i).ok_or("--backend の後に値が必要です")?;
                backend = BackendMode::parse(v).map_err(|e| e.to_string())?;
            }
            "-p" | "--password" => {
                i += 1;
                let v = args.get(i).ok_or("--password の後にパスワードが必要です")?;
                password = Some(v.clone());
            }
            v if !v.starts_with('-') && input.is_none() => {
                input = Some(PathBuf::from(v));
            }
            other => return Err(format!("不正な引数です: {other}")),
        }
        i += 1;
    }
    let in_path = input.ok_or("INPUT パスを指定してください")?;
    let stats = verify_path_with_password(
        &in_path,
        backend,
        GzipLimits::default(),
        password.as_deref(),
    )
    .map_err(|e| e.to_string())?;
    println!("{}", serde_json::to_string_pretty(&stats).unwrap_or_default());
    Ok(())
}
