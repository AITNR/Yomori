"""Fine-tune a local BERT-family encoder for CPU log classification."""

import argparse
import hashlib
import json
from pathlib import Path
from tempfile import TemporaryDirectory
from time import perf_counter
from zipfile import ZIP_STORED, ZipFile


def parse_args():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base", type=Path, required=True, help="Local BERT or XLM-RoBERTa checkpoint directory")
    parser.add_argument("--real", type=Path, nargs="+", required=True, help="Real training JSONL files")
    parser.add_argument("--synthetic", type=Path, nargs="+", required=True, help="Synthetic training JSONL files")
    parser.add_argument("--dev", type=Path, nargs="+", required=True, help="Development JSONL files")
    parser.add_argument("--dev-real", type=Path, nargs="+", help="Reviewed real development JSONL files kept out of fitting and calibration")
    parser.add_argument("--calibration", type=Path, nargs="+", help="Independent real JSONL files for display thresholds")
    parser.add_argument("--reviewed", type=Path, nargs="+", help="Independently labeled real training JSONL files")
    parser.add_argument("--reviewed-weight", type=float, default=1.0, help="Relative training loss weight for reviewed rows")
    parser.add_argument("--out", type=Path, required=True, help="Output directory")
    parser.add_argument("--real-cap", type=int, default=160, help="Maximum real training records per script and label")
    parser.add_argument("--resume", type=Path, help="Initialize from a local trainable-weights.pt checkpoint")
    parser.add_argument("--layers", type=int, default=2, help="Number of final encoder layers to fine-tune")
    parser.add_argument("--epochs", type=int, default=5)
    parser.add_argument("--patience", type=int, default=2)
    parser.add_argument("--batch-size", type=int, default=8)
    parser.add_argument("--threads", type=int, default=4)
    parser.add_argument("--device", choices=("cpu", "cuda", "auto"), default="cpu", help="PyTorch training device")
    parser.add_argument("--max-tokens", type=int, help="Token budget for the current message and its context")
    parser.add_argument("--history-lines", type=int, default=2, help="Maximum previous lines used for inference")
    parser.add_argument("--run-context", action="store_true", help="Consume optional observed run position and configured task")
    parser.add_argument("--generic-cues", action="store_true", help="Train with the shared task-language features")
    quantization = parser.add_mutually_exclusive_group()
    quantization.add_argument("--embedding-int8", action="store_true", help="Quantize embeddings and retain float matrix weights")
    quantization.add_argument("--weight-int8", action="store_true", help="Use int8 weights with float activations")
    parser.add_argument("--lr", type=float, default=3e-5, help="Learning rate for the unfrozen BERT layers")
    parser.add_argument("--head-lr", type=float, default=5e-4)
    parser.add_argument("--seed", type=int, default=29)
    args = parser.parse_args()
    for name in ("layers", "patience", "batch_size", "threads", "lr", "head_lr", "real_cap", "reviewed_weight"):
        if not getattr(args, name) > 0:
            parser.error(f"--{name.replace('_', '-')} must be positive")
    if not args.base.is_dir() or not (args.base / "tokenizer.json").is_file():
        parser.error("--base must be a local pretrained directory containing tokenizer.json")
    if args.max_tokens is not None and not 8 <= args.max_tokens <= 512:
        parser.error("--max-tokens must be between 8 and 512")
    if args.epochs < 0 or (args.epochs == 0 and not args.resume):
        parser.error("--epochs 0 requires an existing --resume checkpoint")
    return args


def quantize_matrix_weights(path):
    import numpy as np
    import onnx
    from onnx import helper, numpy_helper

    model = onnx.load(path)
    graph = model.graph
    weights = {item.name: item for item in graph.initializer if len(item.dims) == 2 and item.data_type == onnx.TensorProto.FLOAT}
    matmul_weights = {node.input[1] for node in graph.node if node.op_type == "MatMul"}
    dequantizers = []
    for name in sorted(matmul_weights & weights.keys()):
        original = weights[name]
        matrix = numpy_helper.to_array(original)
        scale = np.maximum(np.abs(matrix).max(axis=0) / 127, np.finfo(np.float32).tiny)
        quantized = np.rint(matrix / scale).clip(-127, 127).astype(np.int8)
        quantized_name, scale_name = f"{name}.int8", f"{name}.scale"
        graph.initializer.remove(original)
        graph.initializer.extend((numpy_helper.from_array(quantized, quantized_name), numpy_helper.from_array(scale, scale_name)))
        dequantizers.append(helper.make_node("DequantizeLinear", [quantized_name, scale_name], [name], axis=1))
    for node in reversed(dequantizers):
        graph.node.insert(0, node)
    onnx.checker.check_model(model)
    onnx.save(model, path)


def run(args):
    import numpy as np
    import torch
    from onnxruntime.quantization import QuantType, quantize_dynamic
    from tokenizers import Tokenizer
    from torch import nn
    from torch.nn import functional as F
    from torch.nn.utils.rnn import pad_sequence
    from torch.utils.data import DataLoader
    from transformers import AutoConfig, AutoModel

    from universal_log_experiment import (
        LABELS, MAX_HISTORY, MAX_TOKENS, Encoder, Model, calibrate, dense_cues, metrics, model_input, read_rows, sample_by_template,
        softmax, template,
    )

    if args.max_tokens is None:
        args.max_tokens = MAX_TOKENS
    if not 1 <= args.history_lines <= MAX_HISTORY:
        raise ValueError(f"History length must be between 1 and {MAX_HISTORY}")
    device_name = args.device
    if device_name == "auto":
        device_name = "cuda" if torch.cuda.is_available() else "cpu"
    if device_name == "cuda" and not torch.cuda.is_available():
        raise ValueError("CUDA training requires a CUDA-enabled PyTorch installation and a usable NVIDIA device")
    device = torch.device(device_name)
    if device.type == "cuda":
        torch.cuda.reset_peak_memory_stats(device)
        print(json.dumps({"training_device": device_name, "gpu": torch.cuda.get_device_name(device)}), flush=True)
    torch.set_num_threads(args.threads)
    torch.manual_seed(args.seed)
    real = [row for path in args.real for row in read_rows(path, "real")]
    real_available = len(real)
    synthetic = [row for path in args.synthetic for row in read_rows(path, "synthetic")]
    reviewed = [row for path in (args.reviewed or ()) for row in read_rows(path, "real")]
    dev = [row for path in args.dev for row in read_rows(path, "synthetic")]
    dev_real = [row for path in (args.dev_real or ()) for row in read_rows(path, "real")]
    dev += dev_real
    calibration = [row for path in (args.calibration or ()) for row in read_rows(path, "real")]
    calibration_snapshots = {row.snapshot for row in calibration}
    development_snapshots = {row.snapshot for row in dev_real}
    if calibration_snapshots & development_snapshots:
        raise ValueError("Calibration shares an original log snapshot with development")
    if (calibration_snapshots | development_snapshots) & {row.snapshot for row in real + reviewed}:
        raise ValueError("Evaluation shares an original log snapshot with training")
    dev_templates = {template(row.text) for row in dev + calibration}
    if {template(row.text) for row in dev} & {template(row.text) for row in calibration}:
        raise ValueError("Calibration shares message templates with development")
    reviewed_templates = {(row.snapshot, template(row.text)) for row in reviewed}
    real = sample_by_template([row for row in real if (row.snapshot, template(row.text)) not in reviewed_templates],
                              args.real_cap)
    training = [(row, 1.0) for row in real + synthetic] + [(row, args.reviewed_weight) for row in reviewed]
    eligible = [(row, weight) for row, weight in training if template(row.text) not in dev_templates]
    excluded = len(training) - len(eligible)
    train, sample_weights = zip(*eligible, strict=True)
    counts = np.bincount([row.label for row in train], minlength=len(LABELS))
    missing = [label for label, count in zip(LABELS, counts, strict=True) if not count]
    if missing:
        raise ValueError(f"Training needs examples of every class after development overlap removal: {missing}")
    weights = torch.tensor(np.sqrt(counts.max() / counts).clip(1, 4), dtype=torch.float32)

    tokenizer_path = args.base / "tokenizer.json"
    tokenizer = Tokenizer.from_file(str(tokenizer_path))
    tokenizer.enable_truncation(max_length=args.max_tokens)
    tokenizer.no_padding()
    config = AutoConfig.from_pretrained(str(args.base), local_files_only=True)
    if config.model_type not in {"bert", "xlm-roberta"}:
        raise ValueError("Only BERT and XLM-RoBERTa encoders are supported")
    special_tokens = args.base / "special_tokens_map.json"
    separator = "</s>" if config.model_type == "xlm-roberta" else "[SEP]"
    if special_tokens.is_file():
        separator = json.loads(special_tokens.read_text(encoding="utf-8")).get("sep_token", separator)
        if isinstance(separator, dict):
            separator = separator["content"]
    if tokenizer.token_to_id(separator) is None:
        raise ValueError("The local tokenizer has no context separator token")
    pad_id = tokenizer.token_to_id("<pad>" if separator == "</s>" else "[PAD]")
    if pad_id is None:
        pad_id = config.pad_token_id

    input_names = ["input_ids", "attention_mask", "token_type_ids"]
    if args.generic_cues:
        input_names.append("semantic_cues")
    cue_count = len(dense_cues(train[0])) if args.generic_cues else 0

    def collate(examples):
        features, labels, strengths = zip(*examples, strict=True)
        inputs = tuple(pad_sequence(column, batch_first=True, padding_value=pad_id if index == 0 else 0)
                       for index, column in enumerate(zip(*features, strict=True)))
        return inputs, torch.tensor(labels), torch.tensor(strengths, dtype=torch.float32)

    def encode(rows, strengths=None):
        if strengths is None:
            strengths = [1.0] * len(rows)
        encoded = tokenizer.encode_batch([model_input(row, separator, args.history_lines, args.run_context) for row in rows])
        examples = []
        for token, row, strength in zip(encoded, rows, strengths, strict=True):
            features = (torch.tensor(token.ids), torch.tensor(token.attention_mask), torch.tensor(token.type_ids))
            if args.generic_cues:
                features += (torch.from_numpy(dense_cues(row)),)
            examples.append((features, row.label, strength))
        return examples

    def batches(examples, shuffle=False):
        return DataLoader(examples, batch_size=args.batch_size, shuffle=shuffle, collate_fn=collate)

    class Classifier(nn.Module):
        def __init__(self):
            super().__init__()
            self.bert = AutoModel.from_pretrained(
                str(args.base), config=config, local_files_only=True, add_pooling_layer=False,
                attn_implementation="eager",
            )
            if args.max_tokens > self.bert.config.max_position_embeddings:
                raise ValueError("Token limit exceeds the local BERT position limit")
            if len(self.bert.encoder.layer) < args.layers:
                raise ValueError("The local BERT has fewer encoder layers than --layers")
            self.bert.requires_grad_(False)
            self.bert.encoder.layer[-args.layers:].requires_grad_(True)
            self.head = nn.Linear(self.bert.config.hidden_size + cue_count, len(LABELS))

        def forward(self, input_ids, attention_mask, token_type_ids, semantic_cues=None):
            hidden = self.bert(input_ids, attention_mask=attention_mask, token_type_ids=token_type_ids).last_hidden_state
            features = 8 * F.normalize(hidden[:, 0, :], dim=1)
            if semantic_cues is not None:
                features = torch.cat((features, semantic_cues), dim=1)
            return self.head(features)

    model = Classifier().to(device)
    initial_checkpoint_sha256 = None
    if args.resume:
        initial_checkpoint_sha256 = hashlib.sha256(args.resume.read_bytes()).hexdigest()
        checkpoint = torch.load(args.resume, map_location="cpu", weights_only=True)
        names = {name for name, parameter in model.named_parameters() if parameter.requires_grad}
        checkpoint_names = checkpoint["weights"].keys()
        if not {"head.weight", "head.bias"} <= checkpoint_names <= names:
            raise ValueError("Checkpoint and trainable layers do not match")
        if args.generic_cues and checkpoint["weights"]["head.weight"].shape[1] == model.bert.config.hidden_size:
            checkpoint["weights"]["head.weight"] = F.pad(checkpoint["weights"]["head.weight"], (0, cue_count))
        model.load_state_dict(checkpoint["weights"], strict=False)
    encoder_parameters = [p for p in model.bert.parameters() if p.requires_grad]
    optimizer = torch.optim.AdamW([
        {"params": encoder_parameters, "lr": args.lr},
        {"params": model.head.parameters(), "lr": args.head_lr},
    ])
    criterion = nn.CrossEntropyLoss(weight=weights.to(device), reduction="none")
    train_examples = encode(train, sample_weights)
    train_batches = batches(train_examples, shuffle=True)
    dev_batches = batches(encode(dev))
    expected = np.array([row.label for row in dev])
    total_label_weight = sum(float(weights[row.label]) * strength for row, strength in eligible)

    @torch.inference_mode()
    def scores(loader):
        model.eval()
        return torch.cat([model(*(tensor.to(device) for tensor in inputs)).cpu() for inputs, _, _ in loader]).numpy()

    history, best_parameters = [], None
    start_training = perf_counter()
    best_f1, best_epoch = -1, 0
    trainable = {name for name, p in model.named_parameters() if p.requires_grad}
    if args.resume:
        starting_metrics = metrics(expected, softmax(scores(dev_batches)), np.zeros(len(LABELS)))
        best_f1 = starting_metrics["macro_f1"]
        best_parameters = {name: p.detach().clone() for name, p in model.named_parameters() if name in trainable}
        history.append({"epoch": 0, "dev": starting_metrics})
        print(json.dumps({"epoch": 0, "dev_macro_f1": best_f1}), flush=True)
    for epoch in range(1, args.epochs + 1):
        model.train()
        model.bert.eval()
        model.bert.encoder.layer[-args.layers:].train()
        weighted_loss = 0.0
        for inputs, labels, strengths in train_batches:
            inputs = tuple(tensor.to(device) for tensor in inputs)
            labels, strengths = labels.to(device), strengths.to(device)
            optimizer.zero_grad(set_to_none=True)
            numerator = (criterion(model(*inputs), labels) * strengths).sum()
            loss = numerator / (criterion.weight[labels] * strengths).sum()
            loss.backward()
            nn.utils.clip_grad_norm_(model.parameters(), 1.0)
            optimizer.step()
            weighted_loss += numerator.item()
        dev_metrics = metrics(expected, softmax(scores(dev_batches)), np.zeros(len(LABELS)))
        result = {"epoch": epoch, "train_loss": weighted_loss / total_label_weight, "dev": dev_metrics}
        history.append(result)
        print(json.dumps({
            "epoch": epoch, "train_loss": result["train_loss"], "dev_macro_f1": dev_metrics["macro_f1"],
        }), flush=True)
        if dev_metrics["macro_f1"] > best_f1:
            best_f1, best_epoch = dev_metrics["macro_f1"], epoch
            best_parameters = {name: p.detach().clone() for name, p in model.named_parameters() if name in trainable}
        elif epoch - best_epoch >= args.patience:
            break

    model.load_state_dict(best_parameters, strict=False)
    reference = scores(dev_batches)
    train_probabilities = softmax(scores(batches(train_examples)))
    training_seconds = perf_counter() - start_training
    device_info = {"type": device_name}
    if device.type == "cuda":
        device_info.update({"name": torch.cuda.get_device_name(device),
                            "peak_allocated_bytes": torch.cuda.max_memory_allocated(device),
                            "peak_reserved_bytes": torch.cuda.max_memory_reserved(device)})
    del optimizer, criterion
    model.cpu()
    args.out.mkdir(parents=True, exist_ok=True)
    checkpoint = args.out / "trainable-weights.pt"
    staged_checkpoint = checkpoint.with_suffix(".tmp")
    torch.save({"epoch": best_epoch, "weights": {name: p.cpu() for name, p in best_parameters.items()}}, staged_checkpoint)
    staged_checkpoint.replace(checkpoint)
    artifact = args.out / "universal-log-model.zip"
    with TemporaryDirectory(dir=args.out) as directory:
        staging = Path(directory)
        float_path, int8_path = staging / "float.onnx", staging / "classifier.onnx"
        export_inputs = tuple(tensor[:1] for tensor in next(iter(dev_batches))[0])
        dynamic_axes = {name: {0: "batch", 1: "sequence"} for name in input_names[:3]}
        if args.generic_cues:
            dynamic_axes["semantic_cues"] = {0: "batch"}
        torch.onnx.export(
            model, export_inputs, str(float_path), input_names=input_names, output_names=["logits"],
            dynamic_axes={**dynamic_axes, "logits": {0: "batch"}}, opset_version=17, dynamo=False,
        )
        quantize_dynamic(
            float_path, int8_path, weight_type=QuantType.QInt8, per_channel=True,
            op_types_to_quantize=["Gather"] if args.embedding_int8 or args.weight_int8 else ["MatMul", "Gather"],
            extra_options={"MatMulConstBOnly": True},
        )
        if args.weight_int8:
            quantize_matrix_weights(int8_path)
        encoder = Encoder(
            str(int8_path), tokenizer_path.read_text(encoding="utf-8"), merged=True, max_tokens=args.max_tokens,
            separator=separator, history_lines=args.history_lines, use_run_context=args.run_context,
        )
        quantized = encoder.compute(dev)
        calibration_probabilities = softmax(encoder.compute(calibration)) if calibration else None
        del encoder
        probabilities = softmax(quantized)
        reference_probabilities = softmax(reference)
        delta = np.abs(reference - quantized)
        probability_delta = np.abs(reference_probabilities - probabilities)
        top_two = np.sort(reference_probabilities, axis=1)[:, -2:]
        confident = top_two[:, 1] - top_two[:, 0] >= 0.10
        agree = reference.argmax(axis=1) == quantized.argmax(axis=1)
        equivalence = {
            "max_logit_delta": float(delta.max()), "mean_logit_delta": float(delta.mean()),
            "mean_probability_delta": float(probability_delta.mean()),
            "argmax_agreement": float(agree.mean()), "wide_margin_rows": int(confident.sum()),
            "wide_margin_agreement": float(agree[confident].mean()) if confident.any() else None,
        }
        if (not np.isfinite(delta).all() or equivalence["mean_probability_delta"] > 0.05
                or (confident.any() and equivalence["wide_margin_agreement"] < 0.95)):
            raise ValueError(f"ONNX int8 verification failed: {equivalence}")
        if calibration:
            calibration_labels = np.array([row.label for row in calibration])
            thresholds = calibrate(calibration_labels, calibration_probabilities)
            calibration_metrics = metrics(calibration_labels, calibration_probabilities, thresholds)
        else:
            thresholds = calibrate(expected, probabilities)
            calibration_metrics = None
        candidate = staging / artifact.name
        approach = "hybrid" if args.generic_cues else "semantic"
        with ZipFile(candidate, "w", compression=ZIP_STORED) as package:
            package.writestr("manifest.json", json.dumps({
                "version": 1, "approach": approach, "labels": LABELS, "thresholds": thresholds.tolist(),
                "max_tokens": args.max_tokens, "context_separator": separator, "history_lines": args.history_lines,
                "run_context": args.run_context,
            }))
            package.write(int8_path, "classifier.onnx")
            package.write(tokenizer_path, "tokenizer.json")
            for name in ("README.md", "provenance.json"):
                if (args.base / name).is_file():
                    package.write(args.base / name, name)
        packaged = Model(candidate)
        np.testing.assert_allclose(packaged.scores(dev[:8]), quantized[:8], atol=1e-6, rtol=1e-6)
        del packaged
        report = {
            "selected": approach, "encoder": config.model_type, "best_epoch": best_epoch,
            "seed": args.seed, "layers": args.layers,
            "initial_checkpoint_sha256": initial_checkpoint_sha256,
            "batch_size": args.batch_size, "max_tokens": args.max_tokens, "history_lines": args.history_lines, "lr": args.lr,
            "head_lr": args.head_lr, "reviewed_weight": args.reviewed_weight,
            "training_device": device_info, "training_seconds": training_seconds,
            "run_context": args.run_context,
            "run_context_rows": {"train": sum(row.run_context is not None for row in train),
                                 "dev": sum(row.run_context is not None for row in dev),
                                 "calibration": sum(row.run_context is not None for row in calibration)},
            "quantization": "weight_int8" if args.weight_int8 else "embedding_int8" if args.embedding_int8 else "dynamic_int8",
            "trainable_parameters": sum(p.numel() for p in model.parameters() if p.requires_grad),
            "input_counts": {"real_available": real_available, "real_sampled": len(real), "reviewed": len(reviewed),
                             "synthetic": len(synthetic), "train": len(train), "dev": len(dev),
                             "calibration": len(calibration), "excluded_eval_overlap": excluded},
            "train_class_counts": dict(zip(LABELS, counts.tolist(), strict=True)),
            "class_weights": dict(zip(LABELS, weights.tolist(), strict=True)),
            "datasets": [{"role": role, "file": path.name, "sha256": hashlib.sha256(path.read_bytes()).hexdigest()}
                         for role in ("real", "synthetic", "reviewed", "dev", "dev_real", "calibration")
                         for path in (getattr(args, role) or ())],
            "epochs": history,
            "train_pytorch": metrics(np.array([row.label for row in train]), train_probabilities, thresholds),
            "dev_pytorch": metrics(expected, reference_probabilities, thresholds),
            "dev_int8": metrics(expected, probabilities, thresholds),
            "calibration_int8": calibration_metrics,
            "thresholds": dict(zip(LABELS, thresholds.tolist(), strict=True)),
            "pytorch_int8_comparison": equivalence,
            "model_bytes": candidate.stat().st_size,
            "model_sha256": hashlib.sha256(candidate.read_bytes()).hexdigest(),
        }
        staged_report = staging / "evaluation.json"
        staged_report.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        candidate.replace(artifact)
        staged_report.replace(args.out / staged_report.name)
    print(json.dumps({"best_epoch": best_epoch, "dev_int8_macro_f1": report["dev_int8"]["macro_f1"],
                      "model_bytes": report["model_bytes"], "pytorch_int8_comparison": equivalence}), flush=True)


if __name__ == "__main__":
    run(parse_args())
