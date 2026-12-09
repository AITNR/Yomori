"""Fine-tune a local BGE-small-zh BERT for CPU log classification."""

import argparse
import hashlib
import json
from pathlib import Path
from tempfile import TemporaryDirectory
from zipfile import ZIP_STORED, ZipFile


def parse_args():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base", type=Path, required=True, help="Local BAAI/bge-small-zh-v1.5 directory")
    parser.add_argument("--real", type=Path, nargs="+", required=True, help="Real training JSONL files")
    parser.add_argument("--synthetic", type=Path, nargs="+", required=True, help="Synthetic training JSONL files")
    parser.add_argument("--dev", type=Path, nargs="+", required=True, help="Development JSONL files")
    parser.add_argument("--out", type=Path, required=True, help="Output directory")
    parser.add_argument("--real-cap", type=int, default=160, help="Maximum real training records per script and label")
    parser.add_argument("--resume", type=Path, help="Initialize from a local trainable-weights.pt checkpoint")
    parser.add_argument("--layers", type=int, choices=(1, 2), default=2)
    parser.add_argument("--epochs", type=int, default=5)
    parser.add_argument("--patience", type=int, default=2)
    parser.add_argument("--batch-size", type=int, default=8)
    parser.add_argument("--threads", type=int, default=4)
    parser.add_argument("--lr", type=float, default=3e-5, help="Learning rate for the unfrozen BERT layers")
    parser.add_argument("--head-lr", type=float, default=5e-4)
    parser.add_argument("--seed", type=int, default=29)
    args = parser.parse_args()
    for name in ("epochs", "patience", "batch_size", "threads", "lr", "head_lr", "real_cap"):
        if not getattr(args, name) > 0:
            parser.error(f"--{name.replace('_', '-')} must be positive")
    if not args.base.is_dir() or not (args.base / "tokenizer.json").is_file():
        parser.error("--base must be a local pretrained directory containing tokenizer.json")
    return args


def run(args):
    import numpy as np
    import torch
    from onnxruntime.quantization import QuantType, quantize_dynamic
    from tokenizers import Tokenizer
    from torch import nn
    from torch.nn import functional as F
    from torch.nn.utils.rnn import pad_sequence
    from torch.utils.data import DataLoader
    from transformers import BertModel

    from universal_log_experiment import (
        LABELS, MAX_TOKENS, Encoder, Model, calibrate, metrics, read_rows, sample_by_template, softmax, template,
    )

    torch.set_num_threads(args.threads)
    torch.manual_seed(args.seed)
    real = [row for path in args.real for row in read_rows(path, "real")]
    real_available = len(real)
    real = sample_by_template(real, args.real_cap)
    synthetic = [row for path in args.synthetic for row in read_rows(path, "synthetic")]
    dev = [row for path in args.dev for row in read_rows(path, "synthetic")]
    dev_templates = {template(row.text) for row in dev}
    train = [row for row in real + synthetic if template(row.text) not in dev_templates]
    excluded = len(real) + len(synthetic) - len(train)
    counts = np.bincount([row.label for row in train], minlength=len(LABELS))
    missing = [label for label, count in zip(LABELS, counts, strict=True) if not count]
    if missing:
        raise ValueError(f"Training needs examples of every class after development overlap removal: {missing}")
    weights = torch.tensor(np.sqrt(counts.max() / counts).clip(1, 4), dtype=torch.float32)

    tokenizer_path = args.base / "tokenizer.json"
    tokenizer = Tokenizer.from_file(str(tokenizer_path))
    tokenizer.enable_truncation(max_length=MAX_TOKENS)
    tokenizer.no_padding()

    input_names = ["input_ids", "attention_mask", "token_type_ids"]

    def collate(examples):
        features, labels = zip(*examples, strict=True)
        inputs = tuple(pad_sequence(column, batch_first=True) for column in zip(*features, strict=True))
        return inputs, torch.tensor(labels)

    def encode(rows):
        encoded = tokenizer.encode_batch([" [SEP] ".join((row.text, *reversed(row.context))) for row in rows])
        return [
            ((torch.tensor(token.ids), torch.tensor(token.attention_mask), torch.tensor(token.type_ids)), row.label)
            for token, row in zip(encoded, rows, strict=True)
        ]

    def batches(examples, shuffle=False):
        return DataLoader(examples, batch_size=args.batch_size, shuffle=shuffle, collate_fn=collate)

    class Classifier(nn.Module):
        def __init__(self):
            super().__init__()
            self.bert = BertModel.from_pretrained(
                str(args.base), local_files_only=True, add_pooling_layer=False, attn_implementation="eager",
            )
            if len(self.bert.encoder.layer) < args.layers:
                raise ValueError("The local BERT has fewer encoder layers than --layers")
            self.bert.requires_grad_(False)
            self.bert.encoder.layer[-args.layers:].requires_grad_(True)
            self.head = nn.Linear(self.bert.config.hidden_size, len(LABELS))

        def forward(self, input_ids, attention_mask, token_type_ids):
            hidden = self.bert(input_ids, attention_mask=attention_mask, token_type_ids=token_type_ids).last_hidden_state
            return self.head(8 * F.normalize(hidden[:, 0, :], dim=1))

    model = Classifier()
    initial_checkpoint_sha256 = None
    if args.resume:
        initial_checkpoint_sha256 = hashlib.sha256(args.resume.read_bytes()).hexdigest()
        checkpoint = torch.load(args.resume, map_location="cpu", weights_only=True)
        names = {name for name, parameter in model.named_parameters() if parameter.requires_grad}
        if checkpoint["weights"].keys() != names:
            raise ValueError("Checkpoint and trainable layers do not match")
        model.load_state_dict(checkpoint["weights"], strict=False)
    encoder_parameters = [p for p in model.bert.parameters() if p.requires_grad]
    optimizer = torch.optim.AdamW([
        {"params": encoder_parameters, "lr": args.lr},
        {"params": model.head.parameters(), "lr": args.head_lr},
    ])
    criterion = nn.CrossEntropyLoss(weight=weights)
    train_examples = encode(train)
    train_batches = batches(train_examples, shuffle=True)
    dev_batches = batches(encode(dev))
    expected = np.array([row.label for row in dev])
    total_label_weight = float(counts @ weights.numpy())

    @torch.inference_mode()
    def scores(loader):
        model.eval()
        return torch.cat([model(*inputs) for inputs, _ in loader]).numpy()

    history, best_parameters = [], None
    best_f1, best_epoch = -1, 0
    trainable = {name for name, p in model.named_parameters() if p.requires_grad}
    for epoch in range(1, args.epochs + 1):
        model.train()
        model.bert.eval()
        model.bert.encoder.layer[-args.layers:].train()
        weighted_loss = 0.0
        for inputs, labels in train_batches:
            optimizer.zero_grad(set_to_none=True)
            loss = criterion(model(*inputs), labels)
            loss.backward()
            nn.utils.clip_grad_norm_(model.parameters(), 1.0)
            optimizer.step()
            weighted_loss += loss.item() * weights[labels].sum().item()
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
    args.out.mkdir(parents=True, exist_ok=True)
    checkpoint = args.out / "trainable-weights.pt"
    staged_checkpoint = checkpoint.with_suffix(".tmp")
    torch.save({"epoch": best_epoch, "weights": best_parameters}, staged_checkpoint)
    staged_checkpoint.replace(checkpoint)
    artifact = args.out / "universal-log-model.zip"
    with TemporaryDirectory(dir=args.out) as directory:
        staging = Path(directory)
        float_path, int8_path = staging / "float.onnx", staging / "classifier.onnx"
        export_inputs = tuple(tensor[:1] for tensor in next(iter(dev_batches))[0])
        dynamic_axes = {name: {0: "batch", 1: "sequence"} for name in input_names}
        torch.onnx.export(
            model, export_inputs, str(float_path), input_names=input_names, output_names=["logits"],
            dynamic_axes={**dynamic_axes, "logits": {0: "batch"}}, opset_version=17, dynamo=False,
        )
        quantize_dynamic(
            float_path, int8_path, weight_type=QuantType.QInt8, per_channel=True,
            op_types_to_quantize=["MatMul", "Gather"], extra_options={"MatMulConstBOnly": True},
        )
        encoder = Encoder(str(int8_path), tokenizer_path.read_text(encoding="utf-8"), merged=True)
        quantized = encoder.compute(dev)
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
        thresholds = calibrate(expected, probabilities)
        candidate = staging / artifact.name
        with ZipFile(candidate, "w", compression=ZIP_STORED) as package:
            package.writestr("manifest.json", json.dumps({
                "version": 1, "approach": "semantic", "labels": LABELS, "thresholds": thresholds.tolist(),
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
            "selected": "semantic", "best_epoch": best_epoch, "seed": args.seed, "layers": args.layers,
            "initial_checkpoint_sha256": initial_checkpoint_sha256,
            "batch_size": args.batch_size, "lr": args.lr, "head_lr": args.head_lr,
            "trainable_parameters": sum(p.numel() for p in model.parameters() if p.requires_grad),
            "input_counts": {"real_available": real_available, "real_sampled": len(real), "synthetic": len(synthetic), "train": len(train),
                             "dev": len(dev), "excluded_dev_overlap": excluded},
            "train_class_counts": dict(zip(LABELS, counts.tolist(), strict=True)),
            "class_weights": dict(zip(LABELS, weights.tolist(), strict=True)),
            "datasets": [{"role": role, "file": path.name, "sha256": hashlib.sha256(path.read_bytes()).hexdigest()}
                         for role in ("real", "synthetic", "dev") for path in getattr(args, role)],
            "epochs": history,
            "train_pytorch": metrics(
                np.array([row.label for row in train]), softmax(scores(batches(train_examples))), thresholds,
            ),
            "dev_pytorch": metrics(expected, reference_probabilities, thresholds),
            "dev_int8": metrics(expected, probabilities, thresholds),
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
