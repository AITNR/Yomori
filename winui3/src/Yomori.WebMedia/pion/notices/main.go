// Generate third-party notices from the linked binary, not a list of guessed
// dependencies. Fail the opt-in build if a linked module cannot be attributed.
package main

import (
	"bytes"
	"debug/buildinfo"
	"encoding/json"
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
)

func must(err error) {
	if err != nil {
		panic(err)
	}
}

func main() {
	info, err := buildinfo.ReadFile(os.Args[1])
	must(err)
	args := []string{"list", "-mod=readonly", "-m", "-json"}
	for _, dep := range info.Deps {
		args = append(args, dep.Path)
	}
	directories, err := exec.Command("go", args...).Output()
	must(err)
	decoder := json.NewDecoder(bytes.NewReader(directories))
	var output bytes.Buffer
	include := func(name, directory string) {
		fmt.Fprintf(&output, "\n===== %s =====\n", name)
		for _, file := range []string{"LICENSE", "PATENTS", "NOTICE", "LICENSES/BSD-3-Clause.txt", "LICENSES/CC0-1.0.txt"} {
			data, err := os.ReadFile(filepath.Join(directory, file))
			if os.IsNotExist(err) && file != "LICENSE" {
				continue
			}
			must(err)
			fmt.Fprintf(&output, "\n%s\n%s\n", file, data)
		}
	}
	include("Go "+info.GoVersion, runtime.GOROOT())
	for _, dep := range info.Deps {
		var mod struct{ Path, Version, Dir string }
		must(decoder.Decode(&mod))
		if mod.Path != dep.Path || mod.Version != dep.Version || mod.Dir == "" || dep.Replace != nil {
			panic("mismatched media module")
		}
		include(mod.Path+" "+mod.Version, mod.Dir)
	}
	must(os.WriteFile(os.Args[2], output.Bytes(), 0644))
}
